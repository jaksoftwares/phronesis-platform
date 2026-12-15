using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

/// <summary>
/// What teachers earn for classes (P8.7, O-03, D-035), set by finance. One-to-one classes pay per hour; group classes
/// pay a base per hour plus an amount per attending learner per hour. The platform fee is deducted from the gross.
/// A new card applies to sessions starting from when it is set; earlier cards stay for the record.
/// </summary>
public sealed class EarningsRates : AggregateRoot
{
    public const decimal MaxAmount = 1_000_000m;
    public const decimal MaxFeePercent = 90m;

    private EarningsRates()
    {
    }

    /// <summary>KES per hour of a one-to-one class.</summary>
    public decimal OneToOnePerHour { get; private set; }

    /// <summary>KES per hour of a group session that at least one learner attended.</summary>
    public decimal GroupPerHour { get; private set; }

    /// <summary>KES per attending learner per hour of a group session.</summary>
    public decimal GroupPerLearnerHour { get; private set; }

    /// <summary>The platform's share of the gross, in percent.</summary>
    public decimal PlatformFeePercent { get; private set; }

    public DateTimeOffset EffectiveFrom { get; private set; }

    public Guid SetByUserId { get; private set; }

    public static Result<EarningsRates> Set(decimal oneToOnePerHour, decimal groupPerHour, decimal groupPerLearnerHour, decimal platformFeePercent, Guid by, DateTimeOffset at)
    {
        var errors = new Dictionary<string, string[]>();
        void Amount(string field, decimal value)
        {
            if (value < 0 || value > MaxAmount || decimal.Round(value, 2) != value)
            {
                errors[field] = [$"Enter an amount from 0 to {MaxAmount:N0} shillings, to the cent."];
            }
        }

        Amount("oneToOnePerHour", oneToOnePerHour);
        Amount("groupPerHour", groupPerHour);
        Amount("groupPerLearnerHour", groupPerLearnerHour);
        if (platformFeePercent < 0 || platformFeePercent > MaxFeePercent || decimal.Round(platformFeePercent, 2) != platformFeePercent)
        {
            errors["platformFeePercent"] = [$"Enter a fee from 0 to {MaxFeePercent}%."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<EarningsRates>(new ValidationError(errors));
        }

        return new EarningsRates
        {
            OneToOnePerHour = oneToOnePerHour,
            GroupPerHour = groupPerHour,
            GroupPerLearnerHour = groupPerLearnerHour,
            PlatformFeePercent = platformFeePercent,
            EffectiveFrom = at,
            SetByUserId = by,
        };
    }

    /// <summary>Gross for a session of <paramref name="minutes"/> with <paramref name="learners"/> earning places.</summary>
    public decimal GrossFor(ClassKind kind, int minutes, int learners)
    {
        var hours = minutes / 60m;
        var perHour = kind == ClassKind.OneToOne ? OneToOnePerHour : GroupPerHour + (GroupPerLearnerHour * learners);
        return decimal.Round(perHour * hours, 2, MidpointRounding.AwayFromZero);
    }

    public decimal FeeOn(decimal gross) => decimal.Round(gross * PlatformFeePercent / 100m, 2, MidpointRounding.AwayFromZero);
}

public enum EarningStatus
{
    /// <summary>Delivered, but no rates were set yet: priced when finance sets them.</summary>
    Pending,

    /// <summary>Owed to the teacher.</summary>
    Earned,

    /// <summary>Included in a payout.</summary>
    Paid,

    /// <summary>Nothing is owed after all (e.g. a teacher no-show upheld), before it was paid.</summary>
    Void,
}

public enum EarningKind
{
    /// <summary>The earning for a delivered session.</summary>
    Session,

    /// <summary>A correction to a session already paid (negative when less was owed).</summary>
    Adjustment,
}

/// <summary>
/// A line in a teacher's earnings ledger (P8.7). There is one session line per delivered session, kept up to date
/// as attendance is marked until it is paid; a change after payment adds an adjustment line instead.
/// </summary>
public sealed class TeacherEarning : AggregateRoot
{
    private TeacherEarning()
    {
    }

    public Guid TeacherUserId { get; private set; }

    public Guid SessionId { get; private set; }

    public Guid OfferingId { get; private set; }

    public EarningKind Kind { get; private set; }

    public ClassKind ClassKind { get; private set; }

    public DateTimeOffset SessionStartsAt { get; private set; }

    public int Minutes { get; private set; }

    /// <summary>The places that earn: attended (and, one-to-one, learner no-shows).</summary>
    public int Learners { get; private set; }

    public decimal Gross { get; private set; }

    public decimal Fee { get; private set; }

    public decimal Net { get; private set; }

    public Guid? RatesId { get; private set; }

    public EarningStatus Status { get; private set; }

    public Guid? PayoutId { get; private set; }

    public string? Note { get; private set; }

    public static TeacherEarning For(ClassSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return new TeacherEarning
        {
            TeacherUserId = session.TeacherUserId,
            SessionId = session.Id,
            OfferingId = session.OfferingId,
            Kind = EarningKind.Session,
            ClassKind = session.Kind,
            SessionStartsAt = session.StartsAt,
            Minutes = (int)(session.EndsAt - session.StartsAt).TotalMinutes,
            Status = EarningStatus.Pending,
        };
    }

    /// <summary>A correction to a paid session: the difference between what is owed now and what its lines already hold.</summary>
    public static TeacherEarning AdjustmentFor(TeacherEarning paid, int learners, decimal gross, decimal fee, Guid? ratesId, string note)
    {
        ArgumentNullException.ThrowIfNull(paid);
        return new TeacherEarning
        {
            TeacherUserId = paid.TeacherUserId,
            SessionId = paid.SessionId,
            OfferingId = paid.OfferingId,
            Kind = EarningKind.Adjustment,
            ClassKind = paid.ClassKind,
            SessionStartsAt = paid.SessionStartsAt,
            Minutes = paid.Minutes,
            Learners = learners,
            Gross = gross,
            Fee = fee,
            Net = gross - fee,
            RatesId = ratesId,
            Status = EarningStatus.Earned,
            Note = note,
        };
    }

    public bool IsOpen => Status is EarningStatus.Pending or EarningStatus.Earned or EarningStatus.Void;

    /// <summary>Sets what the session earns: priced with <paramref name="rates"/>, or pending until there are rates; void if nothing.</summary>
    public void Price(int learners, EarningsRates? rates)
    {
        if (!IsOpen)
        {
            throw new InvalidOperationException("A paid earning is corrected with an adjustment.");
        }

        Learners = learners;
        if (learners == 0)
        {
            (Gross, Fee, Net, RatesId, Status) = (0, 0, 0, rates?.Id, EarningStatus.Void);
            return;
        }

        if (rates is null)
        {
            (Gross, Fee, Net, RatesId, Status) = (0, 0, 0, null, EarningStatus.Pending);
            return;
        }

        Gross = rates.GrossFor(ClassKind, Minutes, learners);
        Fee = rates.FeeOn(Gross);
        Net = Gross - Fee;
        RatesId = rates.Id;
        Status = EarningStatus.Earned;
    }

    public void MarkPaid(Guid payoutId)
    {
        if (Status != EarningStatus.Earned)
        {
            throw new InvalidOperationException("Only an owed earning can be paid.");
        }

        Status = EarningStatus.Paid;
        PayoutId = payoutId;
    }
}

/// <summary>
/// A payment made to a teacher outside the platform (O-03), recorded by finance: it settles every owed line up to a
/// date, for exactly their total.
/// </summary>
public sealed class TeacherPayout : AggregateRoot
{
    public const int MaxReferenceLength = 50;
    public const int MaxNoteLength = 500;

    private TeacherPayout()
    {
    }

    public Guid TeacherUserId { get; private set; }

    /// <summary>Net total of the lines it settles, in KES.</summary>
    public decimal Amount { get; private set; }

    /// <summary>The M-PESA or bank reference of the payment.</summary>
    public string Reference { get; private set; } = string.Empty;

    public DateOnly PaidOn { get; private set; }

    /// <summary>Lines for sessions up to this date (Nairobi time) are settled.</summary>
    public DateOnly Through { get; private set; }

    public int Lines { get; private set; }

    public string? Note { get; private set; }

    public Guid RecordedByUserId { get; private set; }

    public DateTimeOffset RecordedAt { get; private set; }

    public static Result<TeacherPayout> Record(
        Guid teacherUserId, IReadOnlyList<TeacherEarning> owed, string? reference, DateOnly paidOn, DateOnly through, string? note, Guid by, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(owed);
        var errors = new Dictionary<string, string[]>();
        var code = reference?.Trim().ToUpperInvariant() ?? string.Empty;
        var text = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (code.Length is 0 or > MaxReferenceLength)
        {
            errors["reference"] = ["Enter the M-PESA or bank reference of the payment."];
        }

        if (paidOn > NairobiTime.DateOf(at))
        {
            errors["paidOn"] = ["The payment date can't be in the future."];
        }

        if (text is { Length: > MaxNoteLength })
        {
            errors["note"] = [$"Keep the note to {MaxNoteLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure<TeacherPayout>(new ValidationError(errors));
        }

        if (by == teacherUserId)
        {
            return Result.Failure<TeacherPayout>(Error.Forbidden("classes.own_payout", "Someone else in finance records payouts to you."));
        }

        var amount = owed.Sum(e => e.Net);
        if (owed.Count == 0 || amount <= 0)
        {
            return Result.Failure<TeacherPayout>(Error.Conflict("classes.nothing_owed", "Nothing is owed to this teacher up to that date."));
        }

        var payout = new TeacherPayout
        {
            TeacherUserId = teacherUserId,
            Amount = amount,
            Reference = code,
            PaidOn = paidOn,
            Through = through,
            Lines = owed.Count,
            Note = text,
            RecordedByUserId = by,
            RecordedAt = at,
        };
        foreach (var line in owed)
        {
            line.MarkPaid(payout.Id);
        }

        payout.Raise(new TeacherPayoutRecorded(payout.Id, teacherUserId, amount, at));
        return payout;
    }
}

public sealed record TeacherPayoutRecorded(Guid PayoutId, Guid TeacherUserId, decimal Amount, DateTimeOffset At) : DomainEvent(At);
