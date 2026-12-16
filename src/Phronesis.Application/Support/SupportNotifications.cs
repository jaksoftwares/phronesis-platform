using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.Support;

namespace Phronesis.Application.Support;

public interface ISupportEmails
{
    /// <param name="quote">Words quoted in the email, such as the help desk's reply.</param>
    /// <param name="path">The page the button opens in the web app.</param>
    Task SendAsync(EmailAddress to, string subject, string message, string? quote, string button, string path, CancellationToken cancellationToken);
}

/// <summary>
/// After commit (P9.3): tells requesters when their request is received, answered and resolved, and tells the help
/// desk about new requests, replies, assignments and escalations. Internal notes are never sent to requesters.
/// </summary>
internal sealed class SupportNotifications(ISupportTicketRepository tickets, ISupportDirectory directory, ISupportEmails emails, INotifier notifier,
    IPlatformConfiguration platform)
    : IDomainEventHandler<TicketRaised>, IDomainEventHandler<TicketReplied>, IDomainEventHandler<TicketAssigned>,
      IDomainEventHandler<TicketEscalated>, IDomainEventHandler<TicketResolved>
{
    public async Task Handle(TicketRaised domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.TicketId, cancellationToken) is not ({ } t, { } people) || Requester(t, people) is not { } requester)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        await TellAsync(
            domainEvent, "support.ticket_received", requester, words.Of(NoticeTemplates.TicketReceived, ("reference", t.Reference), ("subject", t.Subject)), null, "See your request",
            SupportErrors.RequesterPath(t.Id), cancellationToken);
        foreach (var agent in await SupportTeam.FirstLineAsync(directory, cancellationToken))
        {
            if (agent.Id != t.RequesterUserId)
            {
                await TellAsync(
                    domainEvent, "support.ticket_raised", agent,
                    words.Of(
                        NoticeTemplates.TicketRaised, ("reference", t.Reference), ("subject", t.Subject), ("person", requester.Name),
                        ("category", t.Category.ToString()), ("priority", t.Priority.ToString().ToLowerInvariant())),
                    t.Messages.Count > 0 ? t.Messages[0].Body : null, "Open the request", SupportErrors.StaffPath(t.Id), cancellationToken);
            }
        }
    }

    public async Task Handle(TicketReplied domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.Internal || await LoadAsync(domainEvent.TicketId, cancellationToken) is not ({ } t, { } people)
            || t.Messages.FirstOrDefault(m => m.Id == domainEvent.MessageId) is not { } message)
        {
            return;
        }

        var words = await platform.WordingsAsync(cancellationToken);
        if (domainEvent.ByStaff)
        {
            if (Requester(t, people) is { } requester)
            {
                await TellAsync(
                    domainEvent, "support.reply", requester,
                    words.Of(NoticeTemplates.TicketReply, ("reference", t.Reference), ("subject", t.Subject)), message.Body, "Reply or see your request",
                    SupportErrors.RequesterPath(t.Id), cancellationToken);
            }

            return;
        }

        var name = people.TryGetValue(t.RequesterUserId, out var r) ? r.Name : "The requester";
        foreach (var person in await HandlersAsync(t, cancellationToken))
        {
            await TellAsync(
                domainEvent, "support.requester_reply", person,
                words.Of(NoticeTemplates.TicketRequesterReply, ("reference", t.Reference), ("person", name), ("subject", t.Subject)), message.Body, "Open the request", SupportErrors.StaffPath(t.Id), cancellationToken);
        }
    }

    public async Task Handle(TicketAssigned domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.ByUserId == domainEvent.AssigneeUserId || await LoadAsync(domainEvent.TicketId, cancellationToken) is not ({ } t, _)
            || t.AssigneeUserId != domainEvent.AssigneeUserId
            || (await directory.PeopleAsync([domainEvent.AssigneeUserId], cancellationToken)).GetValueOrDefault(domainEvent.AssigneeUserId) is not { } assignee)
        {
            return;
        }

        await TellAsync(
            domainEvent, "support.assigned", assignee,
            (await platform.WordingsAsync(cancellationToken)).Of(
                NoticeTemplates.TicketAssigned, ("reference", t.Reference), ("subject", t.Subject),
                ("due", Nairobi(t.FirstRespondedAt is null ? t.FirstResponseDue : t.ResolveDue))), null, "Open the request",
            SupportErrors.StaffPath(t.Id), cancellationToken);
    }

    public async Task Handle(TicketEscalated domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.TicketId, cancellationToken) is not ({ } t, { } people))
        {
            return;
        }

        var recipients = (await SupportTeam.EscalationAsync(directory, cancellationToken)).ToList();
        if (t.AssigneeUserId is { } a && people.TryGetValue(a, out var assignee) && recipients.All(p => p.Id != a))
        {
            recipients.Add(assignee);
        }

        var text = (await platform.WordingsAsync(cancellationToken)).Of(
            domainEvent.Automatic ? NoticeTemplates.TicketEscalatedLate : NoticeTemplates.TicketEscalated, ("reference", t.Reference), ("subject", t.Subject));
        foreach (var person in recipients)
        {
            await TellAsync(
                domainEvent, "support.escalated", person, text, t.EscalationReason, "Open the request", SupportErrors.StaffPath(t.Id), cancellationToken);
        }
    }

    public async Task Handle(TicketResolved domainEvent, CancellationToken cancellationToken)
    {
        if (await LoadAsync(domainEvent.TicketId, cancellationToken) is not ({ } t, { } people) || t.Status != TicketStatus.Resolved
            || Requester(t, people) is not { } requester)
        {
            return;
        }

        await TellAsync(
            domainEvent, "support.resolved", requester,
            (await platform.WordingsAsync(cancellationToken)).Of(
                NoticeTemplates.TicketResolved, ("reference", t.Reference), ("subject", t.Subject),
                ("days", SupportTicket.ReopenWindow.Days.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            null, "See your request", SupportErrors.RequesterPath(t.Id), cancellationToken);
    }

    private async Task<(SupportTicket Ticket, IReadOnlyDictionary<Guid, SupportPerson> People)?> LoadAsync(Guid id, CancellationToken cancellationToken) =>
        await tickets.FindAsync(id, cancellationToken) is { } t ? (t, await TicketViews.PeopleAsync([t], directory, cancellationToken)) : null;

    private static SupportPerson? Requester(SupportTicket t, IReadOnlyDictionary<Guid, SupportPerson> people) => people.GetValueOrDefault(t.RequesterUserId);

    /// <summary>The assignee; the first line while nobody has it.</summary>
    private async Task<IReadOnlyList<SupportPerson>> HandlersAsync(SupportTicket t, CancellationToken cancellationToken) =>
        t.AssigneeUserId is { } a && (await directory.PeopleAsync([a], cancellationToken)).GetValueOrDefault(a) is { } assignee
            ? [assignee]
            : await SupportTeam.FirstLineAsync(directory, cancellationToken);

    private static string Nairobi(DateTimeOffset at) =>
        at.ToOffset(TimeSpan.FromHours(3)).ToString("ddd d MMM, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)
            .Replace("AM", "am", StringComparison.Ordinal).Replace("PM", "pm", StringComparison.Ordinal) + " EAT";

    private Task TellAsync(
        IDomainEvent cause, string eventName, SupportPerson to, NoticeText text, string? quote, string button, string path,
        CancellationToken cancellationToken) =>
        notifier.TellAsync(
            cause, eventName, to.Id, NotificationTopic.Support, text.Title, text.Message, path,
            ct => emails.SendAsync(new EmailAddress(to.Email, to.Name), text.Title, text.Email, quote, button, path, ct), cancellationToken);
}
