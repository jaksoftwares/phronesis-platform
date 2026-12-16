using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Classes;

// ---------------------------------------------------------------- ports

public interface IClassQuestionRepository
{
    void Add(ClassQuestion question);

    /// <summary>The question with its answers, tracked.</summary>
    Task<ClassQuestion?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The class's questions with their answers, newest first; hidden ones only when asked for.</summary>
    Task<IReadOnlyList<ClassQuestion>> ForOfferingAsync(Guid offeringId, bool includeHidden, CancellationToken cancellationToken);

    /// <summary>Visible questions the person asked in the class that have no answer yet.</summary>
    Task<int> OpenCountAsync(Guid offeringId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>Who belongs to a class, read from its offering and bookings.</summary>
public interface IClassMembership
{
    /// <summary>
    /// The person's place in the class: its teacher (the offering's, or of any of its sessions), a learner holding or
    /// having held a place, or a guardian who booked one for them. Null if none of these.
    /// </summary>
    Task<ClassQaRole?> RoleAsync(Guid offeringId, Guid userId, CancellationToken cancellationToken);

    /// <summary>The class's teachers: the offering's teacher and those of its sessions.</summary>
    Task<IReadOnlyList<Guid>> TeachersAsync(Guid offeringId, CancellationToken cancellationToken);

    /// <summary>The class's title, or null if there is no such class.</summary>
    Task<string?> TitleAsync(Guid offeringId, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

public sealed record ClassQaPerson(Guid Id, string Name);

/// <summary>Why staff hid a post; shown to staff only.</summary>
public sealed record ClassQaHidden(DateTimeOffset At, string Reason);

public sealed record ClassAnswerView(Guid Id, ClassQaPerson Author, bool ByStaff, string Body, DateTimeOffset CreatedAt, ClassQaHidden? Hidden);

/// <param name="Mine">The viewer asked it.</param>
public sealed record ClassQuestionView(
    Guid Id, ClassQaPerson AskedBy, ClassQaRole AskedAs, string Body, DateTimeOffset AskedAt, DateTimeOffset? AnsweredAt, bool Mine,
    IReadOnlyList<ClassAnswerView> Answers, ClassQaHidden? Hidden);

/// <param name="MyRole">How the viewer takes part: learners and guardians ask, the teacher answers, staff moderate.</param>
public sealed record ClassQuestionBoard(Guid ClassId, string ClassTitle, ClassQaRole MyRole, IReadOnlyList<ClassQuestionView> Questions);

// ---------------------------------------------------------------- shared steps

/// <summary>Works out the viewer's place in a class and shapes questions for them.</summary>
internal sealed class ClassQa(IClassMembership membership, ICurrentUser user)
{
    public Guid Me => user.RequiredUserId;

    public bool IsStaff => user.HasPermission(Permissions.Classes.Questions);

    /// <summary>The viewer's role in the class: their own place first, else staff; null if they have no place in it or there is no such class.</summary>
    public async Task<ClassQaRole?> RoleAsync(Guid offeringId, CancellationToken ct) =>
        await membership.RoleAsync(offeringId, Me, ct)
        ?? (IsStaff && await membership.TitleAsync(offeringId, ct) is not null ? ClassQaRole.Staff : null);

    public async Task<IReadOnlyList<ClassQuestionView>> ViewsAsync(IReadOnlyList<ClassQuestion> questions, bool forStaff, CancellationToken ct)
    {
        var ids = questions.Select(q => q.AskedByUserId).Concat(questions.SelectMany(q => q.Answers).Select(a => a.AuthorUserId)).Distinct().ToList();
        var names = await membership.NamesAsync(ids, ct);
        ClassQaPerson Person(Guid id) => new(id, names.GetValueOrDefault(id, string.Empty));

        return questions.Select(q => new ClassQuestionView(
            q.Id, Person(q.AskedByUserId), q.AskedAs, q.Body, q.AskedAt, q.AnsweredAt, q.AskedByUserId == Me,
            q.Answers.Where(a => forStaff || !a.IsHidden).OrderBy(a => a.CreatedAt)
                .Select(a => new ClassAnswerView(a.Id, Person(a.AuthorUserId), a.ByStaff, a.Body, a.CreatedAt,
                    forStaff && a.IsHidden ? new ClassQaHidden(a.HiddenAt!.Value, a.HiddenReason!) : null)).ToList(),
            forStaff && q.IsHidden ? new ClassQaHidden(q.HiddenAt!.Value, q.HiddenReason!) : null)).ToList();
    }
}

// ---------------------------------------------------------------- members

/// <summary>A class's questions and answers, for its learners, guardians, teacher and staff. Members don't see hidden posts.</summary>
public sealed record GetClassQuestions(Guid ClassId) : IQuery<ClassQuestionBoard>;

internal sealed class GetClassQuestionsHandler(ClassQa qa, IClassMembership membership, IClassQuestionRepository questions)
    : IQueryHandler<GetClassQuestions, ClassQuestionBoard>
{
    public async Task<Result<ClassQuestionBoard>> Handle(GetClassQuestions query, CancellationToken ct)
    {
        var role = await qa.RoleAsync(query.ClassId, ct);
        if (role is null || await membership.TitleAsync(query.ClassId, ct) is not { } title)
        {
            return ClassQaErrors.NotFound;
        }

        var forStaff = role == ClassQaRole.Staff;
        var list = await questions.ForOfferingAsync(query.ClassId, includeHidden: forStaff, ct);
        return new ClassQuestionBoard(query.ClassId, title, role.Value, await qa.ViewsAsync(list, forStaff, ct));
    }
}

[Audited("classes.question_ask")]
public sealed record AskClassQuestion(Guid ClassId, string Body) : ICommand<ClassQuestionView>;

internal sealed class AskClassQuestionHandler(
    ClassQa qa, IClassQuestionRepository questions, IPlatformConfiguration platform, Safeguarding.SafeguardingGate gate, IAuditTrail audit, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<AskClassQuestion, ClassQuestionView>
{
    public async Task<Result<ClassQuestionView>> Handle(AskClassQuestion command, CancellationToken ct)
    {
        var role = await qa.RoleAsync(command.ClassId, ct);
        if (role is null)
        {
            return ClassQaErrors.NotFound;
        }

        if (await gate.RefusalAsync(qa.Me, Domain.Safeguarding.RestrictionKind.Questions, ct) is { } refused)
        {
            return refused;
        }

        var limit = await platform.SettingAsync(SystemSettings.OpenClassQuestions, ct);
        if (role is ClassQaRole.Learner or ClassQaRole.Guardian && await questions.OpenCountAsync(command.ClassId, qa.Me, ct) >= limit)
        {
            return ClassQaErrors.TooManyOpen(limit);
        }

        var asked = ClassQuestion.Ask(command.ClassId, qa.Me, role.Value, command.Body, clock.UtcNow);
        if (asked.IsFailure)
        {
            return asked.Error;
        }

        questions.Add(asked.Value);
        audit.Record("classes.question_ask", "ClassQuestion", asked.Value.Id.ToString(), null, new { command.ClassId });
        await unitOfWork.FlushAsync(ct);
        return (await qa.ViewsAsync([asked.Value], forStaff: false, ct))[0];
    }
}

/// <summary>The class's teacher answers a question; staff who look after classes may too.</summary>
[Audited("classes.question_answer")]
public sealed record AnswerClassQuestion(Guid ClassId, Guid QuestionId, string Body) : ICommand<ClassQuestionView>;

internal sealed class AnswerClassQuestionHandler(
    ClassQa qa, IClassQuestionRepository questions, Safeguarding.SafeguardingGate gate, IAuditTrail audit, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<AnswerClassQuestion, ClassQuestionView>
{
    public async Task<Result<ClassQuestionView>> Handle(AnswerClassQuestion command, CancellationToken ct)
    {
        var role = await qa.RoleAsync(command.ClassId, ct);
        var question = role is null ? null : await questions.FindAsync(command.QuestionId, ct);
        if (question is null || question.OfferingId != command.ClassId || (question.IsHidden && role != ClassQaRole.Staff))
        {
            return ClassQaErrors.NotFound;
        }

        if (await gate.RefusalAsync(qa.Me, Domain.Safeguarding.RestrictionKind.Questions, ct) is { } refused)
        {
            return refused;
        }

        var answered = question.Answer(qa.Me, role!.Value, command.Body, clock.UtcNow);
        if (answered.IsFailure)
        {
            return answered.Error;
        }

        audit.Record("classes.question_answer", "ClassQuestion", question.Id.ToString(), null, new { Answer = question.Answers[^1].Id });
        await unitOfWork.FlushAsync(ct);
        return (await qa.ViewsAsync([question], role == ClassQaRole.Staff, ct))[0];
    }
}

// ---------------------------------------------------------------- moderation (staff)

public enum ClassQaModeration
{
    Hide = 1,
    Show,
}

/// <summary>Staff hide a question (with its answers), or one answer, from the class, or show it again. Hidden posts stay on record.</summary>
[Audited("classes.question_moderate")]
public sealed record ModerateClassQuestion(Guid QuestionId, Guid? AnswerId, ClassQaModeration Action, string? Reason) : ICommand<ClassQuestionView>;

internal sealed class ModerateClassQuestionHandler(ClassQa qa, IClassQuestionRepository questions, IAuditTrail audit, IUnitOfWork unitOfWork, IClock clock)
    : ICommandHandler<ModerateClassQuestion, ClassQuestionView>
{
    public async Task<Result<ClassQuestionView>> Handle(ModerateClassQuestion command, CancellationToken ct)
    {
        var question = qa.IsStaff ? await questions.FindAsync(command.QuestionId, ct) : null;
        if (question is null)
        {
            return ClassQaErrors.NotFound;
        }

        var now = clock.UtcNow;
        var done = (command.AnswerId, command.Action) switch
        {
            (null, ClassQaModeration.Hide) => question.Hide(qa.Me, command.Reason, now),
            (null, _) => question.Show(),
            ({ } answer, ClassQaModeration.Hide) => question.HideAnswer(answer, qa.Me, command.Reason, now),
            ({ } answer, _) => question.ShowAnswer(answer),
        };
        if (done.IsFailure)
        {
            return done.Error;
        }

        audit.Record("classes.question_moderate", "ClassQuestion", question.Id.ToString(), null, new { command.AnswerId, command.Action, command.Reason });
        await unitOfWork.FlushAsync(ct);
        return (await qa.ViewsAsync([question], forStaff: true, ct))[0];
    }
}

// ---------------------------------------------------------------- notifications

/// <summary>After commit: a new question goes to the class's teachers; an answer goes to whoever asked.</summary>
internal sealed class ClassQaNotifications(IClassQuestionRepository questions, IClassMembership membership, IIdentityRepository identity, IClassEmails emails, INotifier notifier,
    IPlatformConfiguration platform)
    : IDomainEventHandler<ClassQuestionAsked>, IDomainEventHandler<ClassQuestionAnswered>
{
    public async Task Handle(ClassQuestionAsked domainEvent, CancellationToken cancellationToken)
    {
        var question = await questions.FindAsync(domainEvent.QuestionId, cancellationToken);
        var title = await membership.TitleAsync(domainEvent.OfferingId, cancellationToken);
        if (question is null || question.IsHidden || title is null)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        foreach (var teacherId in await membership.TeachersAsync(domainEvent.OfferingId, cancellationToken))
        {
            var notice = new ClassNotice(
                words.Of(NoticeTemplates.QuestionAsked, ("class", title)),
                null, "The question", question.Body, "Answer it", ClassPageFor.TeacherQuestions, domainEvent.OfferingId);
            await TellAsync(domainEvent, "classes.question_asked", teacherId, notice, cancellationToken);
        }
    }

    public async Task Handle(ClassQuestionAnswered domainEvent, CancellationToken cancellationToken)
    {
        var question = await questions.FindAsync(domainEvent.QuestionId, cancellationToken);
        var title = await membership.TitleAsync(domainEvent.OfferingId, cancellationToken);
        var answer = question?.Answers.FirstOrDefault(a => a.Id == domainEvent.AnswerId);
        if (question is null || answer is null || question.IsHidden || answer.IsHidden || title is null || question.AskedByUserId == domainEvent.AnsweredByUserId)
        {
            return;
        }

        var page = question.AskedAs == ClassQaRole.Guardian ? ClassPageFor.GuardianQuestions : ClassPageFor.LearnerQuestions;
        var notice = new ClassNotice(
            (await platform.WordingsAsync(cancellationToken)).Of(NoticeTemplates.QuestionAnswered, ("class", title)),
            null, "The answer", answer.Body, "See the answer", page, domainEvent.OfferingId);
        await TellAsync(domainEvent, "classes.question_answered", question.AskedByUserId, notice, cancellationToken);
    }

    private async Task TellAsync(IDomainEvent cause, string eventName, Guid userId, ClassNotice notice, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(userId, cancellationToken) is not { } user)
        {
            return;
        }

        await notifier.TellAsync(
            cause, eventName, user.Id, NotificationTopic.Classes, notice.Text.Title, notice.Text.Message, notice.Path,
            ct => emails.SendAsync(new EmailAddress(user.Email, user.DisplayName), notice, ct),
            cancellationToken);
    }
}
