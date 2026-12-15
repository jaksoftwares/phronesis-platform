using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;

namespace Phronesis.Api.Endpoints.Classes;

/// <param name="OneToOnePerHour">KES per hour of a one-to-one class.</param>
/// <param name="GroupPerHour">KES per hour of a group session at least one learner attended.</param>
/// <param name="GroupPerLearnerHour">KES per attending learner per hour of a group session.</param>
/// <param name="PlatformFeePercent">The platform's share of the gross, 0 to 90.</param>
public sealed record SetEarningsRatesRequest(decimal OneToOnePerHour, decimal GroupPerHour, decimal GroupPerLearnerHour, decimal PlatformFeePercent);

/// <param name="Through">Settle owed lines for sessions up to this date (Nairobi time).</param>
/// <param name="Reference">The M-PESA or bank reference of the payment.</param>
/// <param name="PaidOn">When the money was sent.</param>
public sealed record RecordTeacherPayoutRequest(DateOnly Through, string Reference, DateOnly PaidOn, string? Note);

/// <summary>
/// Teacher earnings (P8.7, O-03, D-035): a ledger line per delivered session, priced from finance's rate card with the
/// platform fee deducted; payouts are made outside the platform and recorded by finance.
/// </summary>
internal sealed class EarningsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/teacher/earnings", async (IQueryHandler<GetMyEarnings, EarningsSummary> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyEarnings(), ct)).ToOk())
            .WithTags("Teacher Arena: bookings")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Teaching.Classes)
            .WithName("GetMyEarnings")
            .WithSummary("Your earnings: what is owed, what waits for rates, every line and payout")
            .Produces<EarningsSummary>();

        var finance = api.MapGroup("/admin/earnings")
            .WithTags("Staff Console: teacher earnings")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Earnings.Manage);

        finance.MapGet("/rates", async (IQueryHandler<GetEarningsRates, EarningsRatesHistory> handler, CancellationToken ct) =>
                (await handler.Handle(new GetEarningsRates(), ct)).ToOk())
            .WithName("GetEarningsRates")
            .WithSummary("The current rate card and every earlier one")
            .Produces<EarningsRatesHistory>();

        finance.MapPut("/rates", async (SetEarningsRatesRequest body, ICommandHandler<SetEarningsRates, EarningsRatesHistory> handler, CancellationToken ct) =>
                (await handler.Handle(new SetEarningsRates(body.OneToOnePerHour, body.GroupPerHour, body.GroupPerLearnerHour, body.PlatformFeePercent), ct)).ToOk())
            .WithName("SetEarningsRates")
            .WithSummary("Set what teachers earn from now on; sessions waiting for a first card are priced with it")
            .Produces<EarningsRatesHistory>()
            .ProducesValidationProblem();

        finance.MapGet("/teachers", async (IQueryHandler<ListTeacherBalances, IReadOnlyList<TeacherBalanceView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListTeacherBalances(), ct)).ToOk())
            .WithName("ListTeacherBalances")
            .WithSummary("Every teacher with earnings, most owed first")
            .Produces<IReadOnlyList<TeacherBalanceView>>();

        finance.MapGet("/teachers/{teacherUserId:guid}", async (Guid teacherUserId, IQueryHandler<GetTeacherEarnings, EarningsSummary> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTeacherEarnings(teacherUserId), ct)).ToOk())
            .WithName("GetTeacherEarnings")
            .WithSummary("One teacher's earnings lines and payouts")
            .Produces<EarningsSummary>();

        finance.MapPost("/teachers/{teacherUserId:guid}/payouts", async (
                Guid teacherUserId, RecordTeacherPayoutRequest body, ICommandHandler<RecordTeacherPayout, EarningsSummary> handler, CancellationToken ct) =>
                (await handler.Handle(new RecordTeacherPayout(teacherUserId, body.Through, body.Reference, body.PaidOn, body.Note), ct)).ToOk())
            .WithName("RecordTeacherPayout")
            .WithSummary("Record a payment made outside the platform; it settles every owed line up to a date, for exactly their total")
            .Produces<EarningsSummary>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
