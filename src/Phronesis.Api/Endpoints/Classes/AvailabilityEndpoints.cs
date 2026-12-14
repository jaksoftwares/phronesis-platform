using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;
using Phronesis.Domain.Classes;

namespace Phronesis.Api.Endpoints.Classes;

/// <param name="Weekly">Up to 42 weekly times in Nairobi time, on quarter hours; an end of 00:00 means midnight. Times on one day may not overlap.</param>
/// <param name="MinNoticeHours">How far ahead learners must book, 1 to 72 hours (default 12).</param>
/// <param name="HorizonDays">How far ahead learners may book, 7 to 90 days (default 28).</param>
public sealed record SetWeeklyAvailabilityRequest(IReadOnlyList<WeeklyAvailability>? Weekly, int MinNoticeHours, int HorizonDays);

/// <param name="Windows">Up to 6 times that day, in Nairobi time; none closes the day.</param>
public sealed record SetDateAvailabilityRequest(IReadOnlyList<TimeWindow>? Windows);

/// <param name="Reason">Optional note for yourself, up to 200 characters.</param>
public sealed record BlockTimeRequest(DateTimeOffset StartsAt, DateTimeOffset EndsAt, string? Reason);

/// <summary>
/// Teacher availability (P8.2): a weekly pattern in Nairobi time, dates that differ, and blocked periods; the notice
/// learners must give and how far ahead they may book. Learners see the times a one-to-one class can start.
/// </summary>
internal sealed class AvailabilityEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/teacher/availability")
            .WithTags("Teacher Arena: availability")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Teaching.Classes);

        mine.MapGet("/", async (IQueryHandler<GetMyAvailability, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyAvailability(), ct)).ToOk())
            .WithName("GetMyAvailability")
            .WithSummary("Your weekly times, changed dates and blocked time, in Nairobi time")
            .Produces<AvailabilityView>();

        mine.MapPut("/weekly", async (SetWeeklyAvailabilityRequest body, ICommandHandler<SetMyWeeklyAvailability, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetMyWeeklyAvailability(body.Weekly, body.MinNoticeHours, body.HorizonDays), ct)).ToOk())
            .WithName("SetMyWeeklyAvailability")
            .WithSummary("Replace your weekly times, the notice learners give and how far ahead they may book")
            .Produces<AvailabilityView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPut("/dates/{date}", async (DateOnly date, SetDateAvailabilityRequest body, ICommandHandler<SetMyDateAvailability, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetMyDateAvailability(date, body.Windows), ct)).ToOk())
            .WithName("SetMyDateAvailability")
            .WithSummary("Set one date's times instead of the weekly pattern, or close the day")
            .Produces<AvailabilityView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapDelete("/dates/{date}", async (DateOnly date, ICommandHandler<ClearMyDateAvailability, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new ClearMyDateAvailability(date), ct)).ToOk())
            .WithName("ClearMyDateAvailability")
            .WithSummary("Take a date back to your weekly times")
            .Produces<AvailabilityView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/blocks", async (BlockTimeRequest body, ICommandHandler<BlockMyTime, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new BlockMyTime(body.StartsAt, body.EndsAt, body.Reason), ct)).ToOk())
            .WithName("BlockMyTime")
            .WithSummary("Block time across days (leave, travel); it can't overlap time already blocked")
            .Produces<AvailabilityView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapDelete("/blocks/{id:guid}", async (Guid id, ICommandHandler<UnblockMyTime, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new UnblockMyTime(id), ct)).ToOk())
            .WithName("UnblockMyTime")
            .WithSummary("Remove blocked time")
            .Produces<AvailabilityView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapGet("/admin/classes/teachers/{teacherUserId:guid}/availability", async (Guid teacherUserId, IQueryHandler<GetTeacherAvailability, AvailabilityView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTeacherAvailability(teacherUserId), ct)).ToOk())
            .WithTags("Staff Console: classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Classes.Manage)
            .WithName("GetTeacherAvailability")
            .WithSummary("A teacher's weekly times, changed dates and blocked time, for arranging classes")
            .Produces<AvailabilityView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/classes/{id:guid}/times", async (Guid id, DateOnly? from, int? days, IQueryHandler<GetClassTimes, ClassTimes> handler, CancellationToken ct) =>
                (await handler.Handle(new GetClassTimes(id, from, days), ct)).ToOk())
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes)
            .WithName("GetClassTimes")
            .WithSummary("When a one-to-one class can start (Nairobi time), from a date for up to 14 days (default 7), within the teacher's notice and booking horizon")
            .Produces<ClassTimes>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
