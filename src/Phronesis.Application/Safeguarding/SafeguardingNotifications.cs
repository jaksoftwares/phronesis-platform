using System.Globalization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Notifications;
using Phronesis.Application.Support;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Safeguarding;

/// <summary>
/// After commit (P10.5): tells safeguarding staff about new, assigned and escalated concerns, whoever raised one that it was
/// received and closed, and people when a restriction starts or is lifted. Emails give a concern's number, never its words.
/// </summary>
internal sealed class SafeguardingNotifications(
    ISafeguardingRepository repository, ISupportDirectory directory, ISupportEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<ConcernRaised>, IDomainEventHandler<ConcernAssigned>, IDomainEventHandler<ConcernEscalated>, IDomainEventHandler<ConcernClosed>,
      IDomainEventHandler<RestrictionChanged>
{
    public async Task Handle(ConcernRaised domainEvent, CancellationToken cancellationToken)
    {
        if (await repository.FindConcernAsync(domainEvent.ConcernId, cancellationToken) is not { } concern)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        if (await PersonAsync(concern.RaisedByUserId, cancellationToken) is { } reporter)
        {
            await TellAsync(
                domainEvent, "safeguarding.concern_received", reporter, words.Of(NoticeTemplates.ConcernReceived, ("reference", concern.Reference)), null,
                "See your concerns", SafeguardingPaths.MyConcerns, cancellationToken);
        }

        var urgent = domainEvent.Severity == ConcernSeverity.Urgent;
        var staff = await SafeguardingTeam.LeadsAsync(directory, concern.SubjectUserId, cancellationToken);
        if (urgent)
        {
            staff = staff.Concat(await SafeguardingTeam.AdminsAsync(directory, concern.SubjectUserId, cancellationToken)).DistinctBy(p => p.Id).ToList();
        }

        var text = words.Of(urgent ? NoticeTemplates.ConcernUrgent : NoticeTemplates.ConcernNew, ("reference", concern.Reference), ("due", Due(concern)));
        foreach (var person in staff)
        {
            await TellStaffAsync(domainEvent, "safeguarding.concern_raised", person, text, concern, cancellationToken);
        }
    }

    public async Task Handle(ConcernAssigned domainEvent, CancellationToken cancellationToken)
    {
        if (await repository.FindConcernAsync(domainEvent.ConcernId, cancellationToken) is not { } concern || concern.AssigneeUserId != domainEvent.ToUserId
            || await PersonAsync(domainEvent.ToUserId, cancellationToken) is not { } assignee)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(NoticeTemplates.ConcernAssigned, ("reference", concern.Reference));
        await TellStaffAsync(domainEvent, "safeguarding.concern_assigned", assignee, text, concern, cancellationToken);
    }

    public async Task Handle(ConcernEscalated domainEvent, CancellationToken cancellationToken)
    {
        if (await repository.FindConcernAsync(domainEvent.ConcernId, cancellationToken) is not { } concern)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(NoticeTemplates.ConcernEscalated, ("reference", concern.Reference));
        foreach (var person in await SafeguardingTeam.AdminsAsync(directory, concern.SubjectUserId, cancellationToken))
        {
            await TellStaffAsync(domainEvent, "safeguarding.concern_escalated", person, text, concern, cancellationToken);
        }
    }

    public async Task Handle(ConcernClosed domainEvent, CancellationToken cancellationToken)
    {
        if (await repository.FindConcernAsync(domainEvent.ConcernId, cancellationToken) is not { Status: ConcernStatus.Closed } concern
            || await PersonAsync(concern.RaisedByUserId, cancellationToken) is not { } reporter)
        {
            return;
        }

        await TellAsync(
            domainEvent, "safeguarding.concern_closed", reporter,
            (await platform.WordingsAsync(cancellationToken)).Of(NoticeTemplates.ConcernClosed, ("reference", concern.Reference)), null,
            "See your concerns", SafeguardingPaths.MyConcerns, cancellationToken);
    }

    public async Task Handle(RestrictionChanged domainEvent, CancellationToken cancellationToken)
    {
        if (await repository.FindRestrictionAsync(domainEvent.RestrictionId, cancellationToken) is not { } restriction
            || await PersonAsync(restriction.UserId, cancellationToken) is not { } person)
        {
            return;
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            domainEvent.Lifted ? NoticeTemplates.RestrictionLifted : NoticeTemplates.RestrictionStarted, ("activity", RestrictionWords.Of(restriction.Kind)));
        await TellAsync(
            domainEvent, domainEvent.Lifted ? "safeguarding.restriction_lifted" : "safeguarding.restriction_started", person, text,
            domainEvent.Lifted ? null : restriction.Reason, "Open your account", SafeguardingPaths.MyRestrictions, cancellationToken);
    }

    private async Task<SupportPerson?> PersonAsync(Guid id, CancellationToken cancellationToken) =>
        (await directory.PeopleAsync([id], cancellationToken)).GetValueOrDefault(id);

    private static string Due(Concern concern) =>
        NairobiTime.Local(concern.PickUpDue).ToString("d MMM yyyy, h:mm tt", CultureInfo.InvariantCulture)
            .Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal) + " EAT";

    private Task TellStaffAsync(IDomainEvent cause, string eventName, SupportPerson to, NoticeText text, Concern concern, CancellationToken cancellationToken) =>
        TellAsync(cause, eventName, to, text, null, "Open the concern", SafeguardingPaths.Staff(concern.Id), cancellationToken);

    private Task TellAsync(
        IDomainEvent cause, string eventName, SupportPerson to, NoticeText text, string? quote, string button, string path, CancellationToken cancellationToken) =>
        notifier.TellAsync(
            cause, eventName, to.Id, NotificationTopic.Safeguarding, text.Title, text.Message, path,
            ct => emails.SendAsync(new EmailAddress(to.Email, to.Name), text.Title, text.Email, quote, button, path, ct), cancellationToken);
}
