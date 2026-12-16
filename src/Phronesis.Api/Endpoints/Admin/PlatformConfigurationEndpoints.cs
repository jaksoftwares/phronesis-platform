using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Notifications;

namespace Phronesis.Api.Endpoints.Admin;

public sealed record SetSettingRequest(int Value);

/// <summary>
/// Administration (P10.1): system settings, the organisation profile, maintenance mode and the wording of notices.
/// Every change is audited with what it was before.
/// </summary>
internal sealed class PlatformConfigurationEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        MapPublic(api);
        MapSettings(api);
        MapMaintenance(api);
        MapTemplates(api);
    }

    /// <summary>Public by design: the web app shows how to reach the organisation, and that it is closed for maintenance.</summary>
    private static void MapPublic(IEndpointRouteBuilder api)
    {
        api.MapGet("/organisation", async (HttpContext http, IQueryHandler<GetOrganisationContact, OrganisationContact> handler, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "public, max-age=60";
                return (await handler.Handle(new GetOrganisationContact(), ct)).ToOk();
            })
            .AllowAnonymous()
            .StaysOpenDuringMaintenance()
            .WithTags("Platform")
            .WithName("GetOrganisationContact")
            .WithSummary("The organisation's name and how to reach it")
            .Produces<OrganisationContact>();

        api.MapGet("/maintenance", async (HttpContext http, IQueryHandler<GetMaintenanceState, MaintenanceState> handler, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return (await handler.Handle(new GetMaintenanceState(), ct)).ToOk();
            })
            .AllowAnonymous()
            .StaysOpenDuringMaintenance()
            .WithTags("Platform")
            .WithName("GetMaintenanceState")
            .WithSummary("Whether the platform is closed for maintenance, and what to tell people. While it is, other endpoints answer 503")
            .Produces<MaintenanceState>();
    }

    private static void MapSettings(IEndpointRouteBuilder api)
    {
        var settings = api.MapGroup("/admin/settings").WithTags("Admin").RequirePermission(Permissions.Admin.Settings);

        settings.MapGet("/", async (IQueryHandler<ListSettings, IReadOnlyList<SettingView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSettings(), ct)).ToOk())
            .WithName("ListSettings")
            .WithSummary("Every system setting with its value, default and limits")
            .Produces<IReadOnlyList<SettingView>>();

        settings.MapPut("/{key}", async (string key, SetSettingRequest body, ICommandHandler<SetSetting, SettingView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetSetting(key, body.Value), ct)).ToOk())
            .WithName("SetSetting")
            .WithSummary("Change a setting, within its limits. Takes effect at once (audited)")
            .Produces<SettingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        settings.MapDelete("/{key}", async (string key, ICommandHandler<SetSetting, SettingView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetSetting(key, null), ct)).ToOk())
            .WithName("ResetSetting")
            .WithSummary("Put a setting back to its default (audited)")
            .Produces<SettingView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var organisation = api.MapGroup("/admin/organisation").WithTags("Admin").RequirePermission(Permissions.Admin.Settings);

        organisation.MapGet("/", async (IQueryHandler<GetOrganisation, OrganisationView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetOrganisation(), ct)).ToOk())
            .WithName("GetOrganisation")
            .WithSummary("The organisation profile printed on emails, invoices and receipts")
            .Produces<OrganisationView>();

        organisation.MapPut("/", async (SetOrganisation body, ICommandHandler<SetOrganisation, OrganisationView> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SetOrganisation")
            .WithSummary("Replace the organisation profile; details left out are cleared (audited)")
            .Produces<OrganisationView>()
            .ProducesValidationProblem();
    }

    private static void MapMaintenance(IEndpointRouteBuilder api)
    {
        var maintenance = api.MapGroup("/admin/maintenance").WithTags("Admin").RequirePermission(Permissions.Admin.Maintenance);

        maintenance.MapGet("/", async (IQueryHandler<GetMaintenance, MaintenanceView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMaintenance(), ct)).ToOk())
            .WithName("GetMaintenance")
            .WithSummary("Maintenance mode: whether it is on, what people are told, and who last changed it")
            .Produces<MaintenanceView>();

        maintenance.MapPut("/", async (SetMaintenance body, ICommandHandler<SetMaintenance, MaintenanceView> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SetMaintenance")
            .WithSummary("Close the platform to everyone but the people running the maintenance, or open it again. The expected end is only what people are told (audited)")
            .Produces<MaintenanceView>()
            .ProducesValidationProblem();
    }

    private static void MapTemplates(IEndpointRouteBuilder api)
    {
        var templates = api.MapGroup("/admin/notification-templates").WithTags("Notifications").RequirePermission(Permissions.Notifications.Templates);

        templates.MapGet("/", async (NotificationTopic? topic, IQueryHandler<ListNoticeTemplates, IReadOnlyList<NoticeTemplateView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListNoticeTemplates(topic), ct)).ToOk())
            .WithName("ListNotificationTemplates")
            .WithSummary("Every notice's wording, who gets it and what can be filled in; optionally for one topic")
            .Produces<IReadOnlyList<NoticeTemplateView>>();

        templates.MapPut("/{code}", async (string code, NoticeWords body, ICommandHandler<SetNoticeTemplate, NoticeTemplateView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetNoticeTemplate(code, body), ct)).ToOk())
            .WithName("SetNotificationTemplate")
            .WithSummary("Change a notice's wording: its title (also the email's subject), its message, and the email's opening paragraph if it differs (audited)")
            .Produces<NoticeTemplateView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        templates.MapDelete("/{code}", async (string code, ICommandHandler<SetNoticeTemplate, NoticeTemplateView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetNoticeTemplate(code, null), ct)).ToOk())
            .WithName("ResetNotificationTemplate")
            .WithSummary("Go back to a notice's built-in wording (audited)")
            .Produces<NoticeTemplateView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        templates.MapPost("/{code}/preview", async (string code, NoticeWords body, IQueryHandler<PreviewNoticeTemplate, NoticeText> handler, CancellationToken ct) =>
                (await handler.Handle(new PreviewNoticeTemplate(code, body), ct)).ToOk())
            .WithName("PreviewNotificationTemplate")
            .WithSummary("How wording would read with sample details. Saves nothing")
            .Produces<NoticeText>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }
}
