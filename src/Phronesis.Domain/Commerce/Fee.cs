using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>One-off fees, as opposed to plans held for a time.</summary>
public enum FeeKind
{
    /// <summary>Paid once by an approved teacher; with the agreement accepted, it makes them Active (P7.7, O-03).</summary>
    TeacherOnboarding,
}

/// <summary>
/// The price of a one-off fee, set by finance (P7.7). Until a price is set the fee can't be paid. A change applies to
/// invoices issued afterwards; open invoices keep the price they were issued at.
/// </summary>
public sealed class Fee : AggregateRoot
{
    public const decimal MaxPrice = Plan.MaxPrice;

    private Fee()
    {
    }

    public FeeKind Kind { get; private set; }

    public decimal Price { get; private set; }

    public string Currency { get; private set; } = Plan.Currency;

    public DateTimeOffset ChangedAt { get; private set; }

    public Guid ChangedBy { get; private set; }

    public static string NameOf(FeeKind kind) => kind switch
    {
        FeeKind.TeacherOnboarding => "Teacher onboarding fee",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string CodeOf(FeeKind kind) => kind switch
    {
        FeeKind.TeacherOnboarding => "teacher-onboarding",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public string Name => NameOf(Kind);

    public static Result<Fee> Create(FeeKind kind, decimal price, Guid by, DateTimeOffset at)
    {
        var fee = new Fee { Kind = kind };
        var set = fee.SetPrice(price, by, at);
        return set.IsFailure ? Result.Failure<Fee>(set.Error) : fee;
    }

    public Result SetPrice(decimal price, Guid by, DateTimeOffset at)
    {
        if (price < 1 || price > MaxPrice || price != decimal.Truncate(price))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["price"] = [$"Give a price in whole shillings, from 1 to {MaxPrice:N0}."],
            }));
        }

        Price = price;
        ChangedAt = at;
        ChangedBy = by;
        return Result.Success();
    }
}
