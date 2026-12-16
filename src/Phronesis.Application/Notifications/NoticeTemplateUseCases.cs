using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;

namespace Phronesis.Application.Notifications;

/// <param name="Recipient">Who gets it.</param>
/// <param name="Name">When it is sent.</param>
/// <param name="Words">The wording in force.</param>
/// <param name="BuiltIn">The wording it goes back to when reset.</param>
/// <param name="IsBuiltIn">Whether the built-in wording is in force.</param>
/// <param name="Placeholders">What may be filled in; write the name in curly brackets.</param>
public sealed record NoticeTemplateView(
    string Code, NotificationTopic Topic, string Recipient, string Name, NoticeWords Words, NoticeWords BuiltIn, bool IsBuiltIn,
    IReadOnlyList<NoticePlaceholder> Placeholders, Guid? ChangedBy, DateTimeOffset? ChangedAt)
{
    public static NoticeTemplateView Of(NoticeTemplate t, NoticeWording? stored) => new(
        t.Code, t.Topic, t.Recipient, t.Name, stored?.Words ?? t.BuiltIn, t.BuiltIn, stored?.Words is null,
        t.Placeholders.Select(p => NoticePlaceholders.Find(p)!).ToList(), stored?.ChangedBy, stored?.ChangedAt);
}

internal static class NoticeTemplateErrors
{
    public static readonly Error NotFound = Error.NotFound("notifications.template_not_found", "There is no such notification template.");

    /// <summary>Cleans up the words and checks them: present, not too long, and only placeholders this notice can fill.</summary>
    public static Result<NoticeWords> Check(NoticeTemplate template, NoticeWords words)
    {
        var clean = new NoticeWords(
            string.Join(' ', (words.Title ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            (words.Message ?? string.Empty).Trim(),
            string.IsNullOrWhiteSpace(words.Email) ? null : words.Email.Trim());
        if (clean.Email == clean.Message)
        {
            clean = clean with { Email = null };
        }

        var errors = new Dictionary<string, string[]>();
        Check("title", clean.Title, NoticeWording.MaxTitleLength);
        Check("message", clean.Message, NoticeWording.MaxMessageLength);
        if (clean.Email is { } email)
        {
            Check("email", email, NoticeWording.MaxMessageLength);
        }

        return errors.Count > 0 ? new ValidationError(errors) : clean;

        void Check(string field, string text, int max)
        {
            var unknown = NoticeTemplate.NamesIn(text).Distinct(StringComparer.Ordinal).Where(p => !template.Placeholders.Contains(p)).ToList();
            // What is left after the good placeholders: a lone bracket is a placeholder typed wrongly.
            var rest = template.Placeholders.Concat(unknown).Aggregate(text, (t, p) => t.Replace("{" + p + "}", string.Empty, StringComparison.Ordinal));
            if (text.Length == 0)
            {
                errors[field] = ["Write what it should say."];
            }
            else if (text.Length > max)
            {
                errors[field] = [$"Use at most {max} characters."];
            }
            else if (unknown.Count > 0)
            {
                errors[field] = [$"This notice can't fill in {string.Join(", ", unknown.Select(p => "{" + p + "}"))}. "
                    + (template.Placeholders.Count == 0 ? "It has nothing to fill in." : $"Use {string.Join(", ", template.Placeholders.Select(p => "{" + p + "}"))}.")];
            }
            else if (rest.Contains('{', StringComparison.Ordinal) || rest.Contains('}', StringComparison.Ordinal))
            {
                errors[field] = ["Curly brackets are only for what is filled in, written like {" + (template.Placeholders.Count > 0 ? template.Placeholders[0] : "name") + "}."];
            }
        }
    }
}

/// <summary>Every notice with its wording in force, by topic.</summary>
public sealed record ListNoticeTemplates(NotificationTopic? Topic = null) : IQuery<IReadOnlyList<NoticeTemplateView>>;

internal sealed class ListNoticeTemplatesHandler(IPlatformConfigurationRepository repository)
    : IQueryHandler<ListNoticeTemplates, IReadOnlyList<NoticeTemplateView>>
{
    public async Task<Result<IReadOnlyList<NoticeTemplateView>>> Handle(ListNoticeTemplates query, CancellationToken cancellationToken)
    {
        var stored = (await repository.WordingsAsync(cancellationToken)).ToDictionary(w => w.Code, StringComparer.Ordinal);
        return NoticeTemplates.All.Where(t => query.Topic is null || t.Topic == query.Topic)
            .Select(t => NoticeTemplateView.Of(t, stored.GetValueOrDefault(t.Code))).ToList();
    }
}

/// <param name="Words">Null goes back to the built-in wording.</param>
[Audited("notifications.template_set")]
public sealed record SetNoticeTemplate(string Code, NoticeWords? Words) : ICommand<NoticeTemplateView>;

internal sealed class SetNoticeTemplateHandler(
    IPlatformConfigurationRepository repository, IPlatformConfiguration platform, IAuditTrail audit, ICurrentUser user, IClock clock)
    : ICommandHandler<SetNoticeTemplate, NoticeTemplateView>
{
    public async Task<Result<NoticeTemplateView>> Handle(SetNoticeTemplate command, CancellationToken cancellationToken)
    {
        if (NoticeTemplates.Find(command.Code) is not { } template)
        {
            return NoticeTemplateErrors.NotFound;
        }

        NoticeWords? words = null;
        if (command.Words is not null)
        {
            var check = NoticeTemplateErrors.Check(template, command.Words);
            if (check.IsFailure)
            {
                return check.Error;
            }

            // Saving the built-in wording unchanged is the same as resetting it.
            words = check.Value == template.BuiltIn ? null : check.Value;
        }

        var stored = await repository.WordingAsync(template.Code, cancellationToken);
        var before = stored.Words;
        if (stored.Set(words, user.RequiredUserId, clock.UtcNow))
        {
            audit.Record("notifications.template_set", nameof(NoticeWording), stored.Code, before ?? template.BuiltIn, stored.Words ?? template.BuiltIn);
            platform.Invalidate();
        }

        return NoticeTemplateView.Of(template, stored);
    }
}

/// <summary>How wording would read with sample values, checked the same way as when it is saved. Saves nothing.</summary>
public sealed record PreviewNoticeTemplate(string Code, NoticeWords Words) : IQuery<NoticeText>;

internal sealed class PreviewNoticeTemplateHandler : IQueryHandler<PreviewNoticeTemplate, NoticeText>
{
    public Task<Result<NoticeText>> Handle(PreviewNoticeTemplate query, CancellationToken cancellationToken)
    {
        if (NoticeTemplates.Find(query.Code) is not { } template)
        {
            return Task.FromResult<Result<NoticeText>>(NoticeTemplateErrors.NotFound);
        }

        var check = NoticeTemplateErrors.Check(template, query.Words);
        return Task.FromResult<Result<NoticeText>>(
            check.IsFailure ? check.Error : NoticeWordings.Fill(check.Value, NoticePlaceholders.Samples));
    }
}
