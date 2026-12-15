using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Features;
using Phronesis.Application.Notifications;

namespace Phronesis.Api.Endpoints.Notifications;

/// <param name="Topics">Topics to change; topics left out keep their setting.</param>
public sealed record SetNotificationPreferencesRequest(IReadOnlyList<TopicPreferenceChoice> Topics);

/// <summary>
/// The notification centre (P9.1): everyone's in-app inbox and how each topic reaches them by email. Notices are made by
/// the modules' event handlers; these endpoints read them and change the settings.
/// </summary>
internal sealed class NotificationEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var inbox = api.MapGroup("/me/notifications")
            .WithTags("Notifications")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Messaging);

        inbox.MapGet("/", async (bool? unread, int? page, int? size, IQueryHandler<ListMyNotifications, PagedResult<NotificationView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyNotifications(unread ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListMyNotifications")
            .WithSummary("Your notifications, newest first; unread=true for the unread ones only")
            .Produces<PageEnvelope<NotificationView>>();

        inbox.MapGet("/unread-count", async (IQueryHandler<CountMyUnreadNotifications, UnreadCount> handler, CancellationToken ct) =>
                (await handler.Handle(new CountMyUnreadNotifications(), ct)).ToOk())
            .WithName("CountMyUnreadNotifications")
            .WithSummary("How many of your notifications are unread, for the bell")
            .Produces<UnreadCount>();

        inbox.MapPost("/{id:guid}/read", async (Guid id, ICommandHandler<MarkNotificationRead, NotificationView> handler, CancellationToken ct) =>
                (await handler.Handle(new MarkNotificationRead(id), ct)).ToOk())
            .WithName("MarkNotificationRead")
            .WithSummary("Mark one of your notifications read")
            .Produces<NotificationView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        inbox.MapPost("/read-all", async (ICommandHandler<MarkAllNotificationsRead, UnreadCount> handler, CancellationToken ct) =>
                (await handler.Handle(new MarkAllNotificationsRead(), ct)).ToOk())
            .WithName("MarkAllNotificationsRead")
            .WithSummary("Mark all your notifications read")
            .Produces<UnreadCount>();

        var settings = api.MapGroup("/me/notification-preferences")
            .WithTags("Notifications")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Messaging);

        settings.MapGet("/", async (IQueryHandler<GetMyNotificationPreferences, NotificationPreferencesView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyNotificationPreferences(), ct)).ToOk())
            .WithName("GetMyNotificationPreferences")
            .WithSummary("How each topic reaches you by email: at once, in a daily digest, or not at all (account, payment and safeguarding notices always at once)")
            .Produces<NotificationPreferencesView>();

        settings.MapPut("/", async (SetNotificationPreferencesRequest body, ICommandHandler<SetMyNotificationPreferences, NotificationPreferencesView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetMyNotificationPreferences(body.Topics), ct)).ToOk())
            .WithName("SetMyNotificationPreferences")
            .WithSummary("Change how topics reach you by email; topics left out keep their setting")
            .Produces<NotificationPreferencesView>()
            .ProducesValidationProblem();
    }
}
