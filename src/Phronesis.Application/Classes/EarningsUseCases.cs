using Phronesis.Application.Abstractions;
using Phronesis.Application.People;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Classes;

// ---------------------------------------------------------------- ports

public interface IEarningsRepository
{
    void Add(EarningsRates rates);

    void Add(TeacherEarning earning);

    void Add(TeacherPayout payout);

    /// <summary>The card for a session starting at <paramref name="at"/>: the latest set by then, or the first ever for sessions before any.</summary>
    Task<EarningsRates?> RatesForAsync(DateTimeOffset at, CancellationToken cancellationToken);

    /// <summary>Every card, newest first.</summary>
    Task<IReadOnlyList<EarningsRates>> RatesHistoryAsync(CancellationToken cancellationToken);

    /// <summary>A session's lines (the session line and any adjustments), tracked.</summary>
    Task<IReadOnlyList<TeacherEarning>> SessionLinesAsync(Guid sessionId, CancellationToken cancellationToken);

    /// <summary>Session lines waiting for rates, tracked.</summary>
    Task<IReadOnlyList<TeacherEarning>> PendingAsync(CancellationToken cancellationToken);

    /// <summary>The teacher's owed lines for sessions starting before <paramref name="before"/>, tracked, locked against another payout.</summary>
    Task<IReadOnlyList<TeacherEarning>> OwedAsync(Guid teacherUserId, DateTimeOffset before, CancellationToken cancellationToken);

    /// <summary>The teacher's lines, newest session first.</summary>
    Task<IReadOnlyList<TeacherEarning>> LinesAsync(Guid teacherUserId, int limit, CancellationToken cancellationToken);

    Task<IReadOnlyList<TeacherPayout>> PayoutsAsync(Guid? teacherUserId, int limit, CancellationToken cancellationToken);

    /// <summary>Per teacher with any line: owed total and lines, lines pending rates, paid total, last payout date.</summary>
    Task<IReadOnlyList<(Guid TeacherUserId, decimal Owed, int OwedLines, int Pending, decimal Paid, DateOnly? LastPaidOn)>> BalancesAsync(CancellationToken cancellationToken);
}

// ---------------------------------------------------------------- views

public sealed record EarningsRatesView(
    Guid Id, decimal OneToOnePerHour, decimal GroupPerHour, decimal GroupPerLearnerHour, decimal PlatformFeePercent, DateTimeOffset EffectiveFrom, ClassPerson SetBy);

/// <param name="Current">The card applied to new sessions; null until finance sets one.</param>
public sealed record EarningsRatesHistory(EarningsRatesView? Current, IReadOnlyList<EarningsRatesView> History);

/// <param name="SessionStartsAt">Nairobi time.</param>
/// <param name="Learners">Places that earned (for an adjustment, the change).</param>
/// <param name="Net">What the teacher is owed for it, in KES, after the platform fee.</param>
public sealed record EarningLineView(
    Guid Id, Guid SessionId, Guid OfferingId, string Title, EarningKind Kind, ClassKind ClassKind, DateTimeOffset SessionStartsAt, int Minutes, int Learners,
    decimal Gross, decimal Fee, decimal Net, EarningStatus Status, Guid? PayoutId, string? Note);

public sealed record PayoutView(
    Guid Id, ClassPerson Teacher, decimal Amount, string Reference, DateOnly PaidOn, DateOnly Through, int Lines, string? Note, ClassPerson RecordedBy, DateTimeOffset RecordedAt);

/// <param name="Owed">Earned and not yet paid, in KES.</param>
/// <param name="Pending">Delivered sessions waiting for finance to set rates.</param>
public sealed record EarningsSummary(ClassPerson Teacher, decimal Owed, int Pending, decimal PaidTotal, IReadOnlyList<EarningLineView> Lines, IReadOnlyList<PayoutView> Payouts);

public sealed record TeacherBalanceView(ClassPerson Teacher, decimal Owed, int OwedLines, int Pending, decimal PaidTotal, DateOnly? LastPaidOn);

// ---------------------------------------------------------------- the ledger

/// <summary>
/// Keeps a session's earnings in step with its bookings (D-035): one-to-one places earn when the credit was used
/// (attended or a learner no-show); group sessions earn a base per hour plus a per-learner amount for those who
/// attended. Nothing is earned for excused absences, cancellations or an upheld teacher no-show.
/// </summary>
internal sealed class ClassEarnings(IEarningsRepository earnings)
{
    public static int EarningPlaces(ClassKind kind, IEnumerable<ClassBooking> bookings) =>
        bookings.Count(b => !b.TeacherNoShow && (b.Status == BookingStatus.Completed || (kind == ClassKind.OneToOne && b.Status == BookingStatus.NoShow)));

    public async Task SettleAsync(ClassSession session, IEnumerable<ClassBooking> bookings, CancellationToken cancellationToken)
    {
        var places = EarningPlaces(session.Kind, bookings);
        var lines = await earnings.SessionLinesAsync(session.Id, cancellationToken);
        var line = lines.SingleOrDefault(l => l.Kind == EarningKind.Session);
        if (line is null)
        {
            if (places == 0)
            {
                return;
            }

            line = TeacherEarning.For(session);
            earnings.Add(line);
        }

        var rates = await earnings.RatesForAsync(session.StartsAt, cancellationToken);
        if (line.IsOpen)
        {
            line.Price(places, rates);
            return;
        }

        // Paid already: add the difference between what is owed now and what the lines hold.
        var gross = places == 0 || rates is null ? 0 : rates.GrossFor(session.Kind, line.Minutes, places);
        var fee = rates is null ? 0 : rates.FeeOn(gross);
        var held = lines.Where(l => l.Status != EarningStatus.Void).ToList();
        var (dGross, dFee) = (gross - held.Sum(l => l.Gross), fee - held.Sum(l => l.Fee));
        if (dGross != 0 || dFee != 0)
        {
            var note = places == 0 ? "Nothing is owed for this session after all." : "Attendance changed after payment.";
            earnings.Add(TeacherEarning.AdjustmentFor(line, places - held.Sum(l => l.Learners), dGross, dFee, rates?.Id, note));
        }
    }
}

internal sealed class EarningsViews(IEarningsRepository earnings, IClassOfferingRepository offerings, ITeacherReviewDirectory directory)
{
    public async Task<IReadOnlyList<EarningLineView>> LinesAsync(IReadOnlyList<TeacherEarning> lines, CancellationToken cancellationToken)
    {
        var titles = lines.Count == 0 ? [] : (await offerings.FindManyAsync(lines.Select(l => l.OfferingId).Distinct(), cancellationToken)).ToDictionary(o => o.Id, o => o.Title);
        return lines.Select(l => new EarningLineView(
            l.Id, l.SessionId, l.OfferingId, titles.GetValueOrDefault(l.OfferingId, "Class"), l.Kind, l.ClassKind, NairobiTime.Local(l.SessionStartsAt), l.Minutes,
            l.Learners, l.Gross, l.Fee, l.Net, l.Status, l.PayoutId, l.Note)).ToList();
    }

    public async Task<IReadOnlyList<PayoutView>> PayoutsAsync(IReadOnlyList<TeacherPayout> payouts, CancellationToken cancellationToken)
    {
        var names = await directory.NamesAsync(payouts.SelectMany(p => new[] { p.TeacherUserId, p.RecordedByUserId }).Distinct(), cancellationToken);
        ClassPerson Person(Guid id) => new(id, names.TryGetValue(id, out var n) ? n.Name : "Unknown");
        return payouts.Select(p => new PayoutView(
            p.Id, Person(p.TeacherUserId), p.Amount, p.Reference, p.PaidOn, p.Through, p.Lines, p.Note, Person(p.RecordedByUserId), p.RecordedAt)).ToList();
    }

    public async Task<EarningsSummary> SummaryAsync(Guid teacherUserId, CancellationToken cancellationToken)
    {
        var lines = await earnings.LinesAsync(teacherUserId, 500, cancellationToken);
        var payouts = await earnings.PayoutsAsync(teacherUserId, 100, cancellationToken);
        var names = await directory.NamesAsync([teacherUserId], cancellationToken);
        return new EarningsSummary(
            new ClassPerson(teacherUserId, names.TryGetValue(teacherUserId, out var n) ? n.Name : "Unknown"),
            lines.Where(l => l.Status == EarningStatus.Earned).Sum(l => l.Net),
            lines.Count(l => l.Status == EarningStatus.Pending),
            payouts.Sum(p => p.Amount),
            await LinesAsync(lines, cancellationToken),
            await PayoutsAsync(payouts, cancellationToken));
    }

    public async Task<IReadOnlyList<EarningsRatesView>> RatesAsync(IReadOnlyList<EarningsRates> cards, CancellationToken cancellationToken)
    {
        var names = await directory.NamesAsync(cards.Select(c => c.SetByUserId).Distinct(), cancellationToken);
        return cards.Select(c => new EarningsRatesView(
            c.Id, c.OneToOnePerHour, c.GroupPerHour, c.GroupPerLearnerHour, c.PlatformFeePercent, c.EffectiveFrom,
            new ClassPerson(c.SetByUserId, names.TryGetValue(c.SetByUserId, out var n) ? n.Name : "Unknown"))).ToList();
    }
}

// ---------------------------------------------------------------- finance: rates

public sealed record GetEarningsRates : IQuery<EarningsRatesHistory>;

internal sealed class GetEarningsRatesHandler(IEarningsRepository earnings, EarningsViews views) : IQueryHandler<GetEarningsRates, EarningsRatesHistory>
{
    public async Task<Result<EarningsRatesHistory>> Handle(GetEarningsRates query, CancellationToken cancellationToken)
    {
        var history = await views.RatesAsync(await earnings.RatesHistoryAsync(cancellationToken), cancellationToken);
        return new EarningsRatesHistory(history.Count > 0 ? history[0] : null, history);
    }
}

/// <summary>
/// Sets what teachers earn from now on (amounts in KES per hour, fee in percent). Sessions already delivered keep
/// their price; any waiting for a first card are priced with this one.
/// </summary>
[Audited("classes.earnings_rates")]
public sealed record SetEarningsRates(decimal OneToOnePerHour, decimal GroupPerHour, decimal GroupPerLearnerHour, decimal PlatformFeePercent) : ICommand<EarningsRatesHistory>;

internal sealed class SetEarningsRatesHandler(
    IEarningsRepository earnings, EarningsViews views, ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<SetEarningsRates, EarningsRatesHistory>
{
    public async Task<Result<EarningsRatesHistory>> Handle(SetEarningsRates command, CancellationToken cancellationToken)
    {
        var set = EarningsRates.Set(command.OneToOnePerHour, command.GroupPerHour, command.GroupPerLearnerHour, command.PlatformFeePercent, user.RequiredUserId, clock.UtcNow);
        if (set.IsFailure)
        {
            return set.Error!;
        }

        var rates = set.Value;
        earnings.Add(rates);
        var pending = await earnings.PendingAsync(cancellationToken);
        foreach (var line in pending)
        {
            line.Price(line.Learners, rates);
        }

        audit.Record("classes.earnings_rates", nameof(EarningsRates), rates.Id.ToString(), after: new
        {
            command.OneToOnePerHour, command.GroupPerHour, command.GroupPerLearnerHour, command.PlatformFeePercent, Priced = pending.Count,
        });
        var history = (await views.RatesAsync([rates], cancellationToken))
            .Concat(await views.RatesAsync(await earnings.RatesHistoryAsync(cancellationToken), cancellationToken)).ToList();
        return new EarningsRatesHistory(history[0], history);
    }
}

// ---------------------------------------------------------------- teachers and finance: the ledger

/// <summary>The signed-in teacher's earnings: what is owed, what waits for rates, every line and payout.</summary>
public sealed record GetMyEarnings : IQuery<EarningsSummary>;

internal sealed class GetMyEarningsHandler(EarningsViews views, ICurrentUser user) : IQueryHandler<GetMyEarnings, EarningsSummary>
{
    public async Task<Result<EarningsSummary>> Handle(GetMyEarnings query, CancellationToken cancellationToken) =>
        await views.SummaryAsync(user.RequiredUserId, cancellationToken);
}

/// <summary>Every teacher with earnings, with what is owed to them.</summary>
public sealed record ListTeacherBalances : IQuery<IReadOnlyList<TeacherBalanceView>>;

internal sealed class ListTeacherBalancesHandler(IEarningsRepository earnings, ITeacherReviewDirectory directory)
    : IQueryHandler<ListTeacherBalances, IReadOnlyList<TeacherBalanceView>>
{
    public async Task<Result<IReadOnlyList<TeacherBalanceView>>> Handle(ListTeacherBalances query, CancellationToken cancellationToken)
    {
        var balances = await earnings.BalancesAsync(cancellationToken);
        var names = await directory.NamesAsync(balances.Select(b => b.TeacherUserId), cancellationToken);
        return Result.Success<IReadOnlyList<TeacherBalanceView>>(balances
            .Select(b => new TeacherBalanceView(
                new ClassPerson(b.TeacherUserId, names.TryGetValue(b.TeacherUserId, out var n) ? n.Name : "Unknown"), b.Owed, b.OwedLines, b.Pending, b.Paid, b.LastPaidOn))
            .OrderByDescending(b => b.Owed).ThenBy(b => b.Teacher.Name, StringComparer.Ordinal).ToList());
    }
}

/// <summary>One teacher's earnings, for finance.</summary>
public sealed record GetTeacherEarnings(Guid TeacherUserId) : IQuery<EarningsSummary>;

internal sealed class GetTeacherEarningsHandler(EarningsViews views) : IQueryHandler<GetTeacherEarnings, EarningsSummary>
{
    public async Task<Result<EarningsSummary>> Handle(GetTeacherEarnings query, CancellationToken cancellationToken) =>
        await views.SummaryAsync(query.TeacherUserId, cancellationToken);
}

/// <summary>
/// Records a payment made to a teacher outside the platform (O-03): it settles every owed line for sessions up to
/// <paramref name="Through"/> (Nairobi date), for exactly their total. Never by the teacher themselves.
/// </summary>
[Audited("classes.payout_record")]
public sealed record RecordTeacherPayout(Guid TeacherUserId, DateOnly Through, string? Reference, DateOnly PaidOn, string? Note) : ICommand<EarningsSummary>;

internal sealed class RecordTeacherPayoutHandler(
    IEarningsRepository earnings, EarningsViews views, ICurrentUser user, IAuditTrail audit, IClock clock) : ICommandHandler<RecordTeacherPayout, EarningsSummary>
{
    public async Task<Result<EarningsSummary>> Handle(RecordTeacherPayout command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var before = NairobiTime.At(command.Through.AddDays(1), TimeOnly.MinValue);
        var owed = await earnings.OwedAsync(command.TeacherUserId, before, cancellationToken);
        var recorded = TeacherPayout.Record(command.TeacherUserId, owed, command.Reference, command.PaidOn, command.Through, command.Note, user.RequiredUserId, now);
        if (recorded.IsFailure)
        {
            return recorded.Error!;
        }

        var payout = recorded.Value;
        earnings.Add(payout);
        audit.Record("classes.payout_record", nameof(TeacherPayout), payout.Id.ToString(), after: new
        {
            payout.TeacherUserId, payout.Amount, payout.Reference, payout.PaidOn, payout.Through, payout.Lines,
        });

        // Built from the tracked lines, which the database won't show as paid until the request commits.
        var summary = await views.SummaryAsync(command.TeacherUserId, cancellationToken);
        var paid = owed.Select(l => l.Id).ToHashSet();
        var lines = summary.Lines.Select(l => paid.Contains(l.Id) ? l with { Status = EarningStatus.Paid, PayoutId = payout.Id } : l).ToList();
        return summary with
        {
            Owed = summary.Owed - payout.Amount,
            PaidTotal = summary.PaidTotal + payout.Amount,
            Lines = lines,
            Payouts = [.. await views.PayoutsAsync([payout], cancellationToken), .. summary.Payouts],
        };
    }
}
