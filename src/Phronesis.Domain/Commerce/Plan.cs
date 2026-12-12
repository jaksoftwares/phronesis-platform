using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>Who a plan is sold to.</summary>
public enum PlanAudience
{
    Learner,
    Teacher,
}

/// <summary>Draft plans are being set up; plans on sale can be bought; withdrawn plans are kept for the record.</summary>
public enum PlanStatus
{
    Draft,
    OnSale,
    Withdrawn,
}

/// <summary>
/// The things a plan can grant (decisions §3.2). Access checks ask "does this person hold X now?", never "have they
/// paid?". Which entitlements a plan grants, and how many credits, is data the business sets per plan.
/// </summary>
public static class EntitlementCatalogue
{
    /// <summary>Opens premium learning resources, optionally only for some grades.</summary>
    public const string ContentPremium = "content.premium";

    /// <summary>Mock exams in the assessment library.</summary>
    public const string MockExams = "assessment.mock_exams";

    /// <summary>A number of one-to-one live sessions (Phase 8), used up as they are booked.</summary>
    public const string SessionCredits = "class.session_credits";

    /// <summary>Joining group live classes (Phase 8).</summary>
    public const string GroupClasses = "class.group_access";

    /// <summary>The Teacher Arena licence: an active teacher may teach live classes while it lasts (checked by the Arena, Phase 8).</summary>
    public const string TeacherArena = "teacher.arena_access";

    /// <summary>Each key with the audience that may be granted it, and whether it carries a quantity or a grade scope.</summary>
    public static readonly IReadOnlyDictionary<string, (PlanAudience Audience, bool Counted, bool GradeScoped)> Kinds =
        new Dictionary<string, (PlanAudience, bool, bool)>(StringComparer.Ordinal)
        {
            [ContentPremium] = (PlanAudience.Learner, false, true),
            [MockExams] = (PlanAudience.Learner, false, false),
            [SessionCredits] = (PlanAudience.Learner, true, false),
            [GroupClasses] = (PlanAudience.Learner, false, false),
            [TeacherArena] = (PlanAudience.Teacher, false, false),
        };

    /// <summary>
    /// One exam paper bought from the store (P7.14): <c>store.paper:{paper id}</c>, held for good unless refunded.
    /// Sold item by item, never by plans, so it is not in <see cref="Kinds"/>.
    /// </summary>
    public const string StorePaperPrefix = "store.paper:";

    public static string StorePaper(Guid paperId) => StorePaperPrefix + paperId.ToString("D");

    /// <summary>The paper a <c>store.paper:</c> key opens, or null for any other key.</summary>
    public static Guid? StorePaperOf(string? key) =>
        key is not null && key.StartsWith(StorePaperPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(key.AsSpan(StorePaperPrefix.Length), "D", out var id) && id != Guid.Empty
            ? id
            : null;

    /// <summary>What can be granted under <paramref name="key"/>: a plan key, or a purchased paper (any audience, uncounted).</summary>
    public static (PlanAudience Audience, bool Counted, bool GradeScoped)? KindOf(string? key) =>
        Kinds.TryGetValue(key ?? string.Empty, out var kind) ? kind
        : StorePaperOf(key) is not null ? (PlanAudience.Learner, false, false)
        : null;
}

/// <summary>One thing a plan grants. <paramref name="Quantity"/> is for counted grants (credits); <paramref name="Grades"/> narrows premium content.</summary>
public sealed record PlanEntitlement(string Key, int? Quantity, IReadOnlyList<int>? Grades);

/// <summary>
/// A plan's length as an ISO-8601 duration: hours, days, weeks, months or years, one unit only, e.g. <c>PT1H</c>,
/// <c>P1D</c>, <c>P1W</c>, <c>P1M</c>, <c>P3M</c>, <c>P1Y</c>. Months and years follow the calendar.
/// </summary>
public sealed partial record PlanDuration
{
    private PlanDuration(string value, int amount, char unit)
    {
        Value = value;
        Amount = amount;
        Unit = unit;
    }

    public string Value { get; }

    public int Amount { get; }

    /// <summary>H, D, W, M or Y.</summary>
    public char Unit { get; }

    public static PlanDuration? Parse(string? value)
    {
        var match = Pattern().Match(value?.Trim().ToUpperInvariant() ?? string.Empty);
        if (!match.Success)
        {
            return null;
        }

        var hours = match.Groups["h"].Success;
        var amount = int.Parse(hours ? match.Groups["h"].Value : match.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
        var unit = hours ? 'H' : match.Groups["u"].Value[0];
        var limit = unit switch { 'H' => 72, 'D' => 90, 'W' => 52, 'M' => 24, _ => 3 };
        return amount < 1 || amount > limit ? null : new PlanDuration(hours ? $"PT{amount}H" : $"P{amount}{unit}", amount, unit);
    }

    /// <summary>When something that starts at <paramref name="start"/> and lasts this long ends.</summary>
    public DateTimeOffset EndFrom(DateTimeOffset start) => Unit switch
    {
        'H' => start.AddHours(Amount),
        'D' => start.AddDays(Amount),
        'W' => start.AddDays(7 * Amount),
        'M' => start.AddMonths(Amount),
        _ => start.AddYears(Amount),
    };

    public override string ToString() => Value;

    [GeneratedRegex(@"^(?:PT(?<h>\d{1,3})H|P(?<n>\d{1,3})(?<u>[DWMY]))$")]
    private static partial Regex Pattern();
}

/// <summary>
/// Something people buy (P7.1): a price in Kenyan shillings for a length of time, granting a set of entitlements.
/// Plans are data: the business sets and changes them in the Staff Console. Orders copy a plan's terms when they
/// are made (P7.3), so changing a plan never changes what someone already bought.
/// </summary>
public sealed partial class Plan : AggregateRoot
{
    public const int MaxNameLength = 80;
    public const int MaxDescriptionLength = 500;
    public const int MaxEntitlements = 10;
    public const decimal MaxPrice = 1_000_000m;
    public const int MaxQuantity = 1000;
    public const string Currency = "KES";

    private Plan()
    {
    }

    /// <summary>Stable, lowercase, used in links and reports, e.g. <c>learner-month</c>. Never changes.</summary>
    public string Code { get; private set; } = string.Empty;

    public PlanAudience Audience { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public string? Description { get; private set; }

    /// <summary>Whole shillings: Paybill payments are in whole shillings.</summary>
    public decimal Price { get; private set; }

    public string Duration { get; private set; } = string.Empty;

    public IReadOnlyList<PlanEntitlement> Entitlements { get; private set; } = [];

    /// <summary>Where it appears in the comparison, lowest first.</summary>
    public int SortOrder { get; private set; }

    public PlanStatus Status { get; private set; }

    public DateTimeOffset? OfferedAt { get; private set; }

    public DateTimeOffset? WithdrawnAt { get; private set; }

    public static Result<Plan> Create(
        string code, PlanAudience audience, string name, string? description, decimal price, string duration,
        IReadOnlyList<PlanEntitlement> entitlements, int sortOrder)
    {
        var errors = new Dictionary<string, string[]>();
        var normalised = code?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!CodePattern().IsMatch(normalised))
        {
            errors["code"] = ["Use 2 to 40 lowercase letters, digits and hyphens, e.g. learner-month."];
        }

        if (!Enum.IsDefined(audience))
        {
            errors["audience"] = ["Choose who the plan is for."];
        }

        var plan = new Plan { Code = normalised, Audience = audience, Status = PlanStatus.Draft };
        foreach (var (key, messages) in plan.Apply(name, description, price, duration, entitlements, sortOrder))
        {
            errors[key] = messages;
        }

        return errors.Count > 0 ? Result.Failure<Plan>(new ValidationError(errors)) : plan;
    }

    /// <summary>Changes the terms. Allowed in any state but withdrawn; people who already bought keep their terms.</summary>
    public Result Update(string name, string? description, decimal price, string duration, IReadOnlyList<PlanEntitlement> entitlements, int sortOrder)
    {
        if (Status == PlanStatus.Withdrawn)
        {
            return Result.Failure(Error.Conflict("commerce.plan_withdrawn", "A withdrawn plan can't be changed. Create a new one."));
        }

        var errors = Apply(name, description, price, duration, entitlements, sortOrder);
        return errors.Count > 0 ? Result.Failure(new ValidationError(errors)) : Result.Success();
    }

    public Result Offer(DateTimeOffset at)
    {
        if (Status != PlanStatus.Draft)
        {
            return Result.Failure(Error.Conflict("commerce.plan_not_draft", "Only a draft plan can be put on sale."));
        }

        Status = PlanStatus.OnSale;
        OfferedAt = at;
        return Result.Success();
    }

    /// <summary>Stops new sales. Subscriptions already bought run to their end.</summary>
    public Result Withdraw(DateTimeOffset at)
    {
        if (Status == PlanStatus.Withdrawn)
        {
            return Result.Failure(Error.Conflict("commerce.plan_withdrawn", "This plan has already been withdrawn."));
        }

        Status = PlanStatus.Withdrawn;
        WithdrawnAt = at;
        return Result.Success();
    }

    private Dictionary<string, string[]> Apply(
        string name, string? description, decimal price, string duration, IReadOnlyList<PlanEntitlement> entitlements, int sortOrder)
    {
        var errors = new Dictionary<string, string[]>();
        var trimmedName = name?.Trim() ?? string.Empty;
        if (trimmedName.Length is 0 or > MaxNameLength)
        {
            errors["name"] = [$"Give the plan a name of up to {MaxNameLength} characters."];
        }

        var text = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (text is { Length: > MaxDescriptionLength })
        {
            errors["description"] = [$"Keep the description to {MaxDescriptionLength} characters."];
        }

        if (price < 1 || price > MaxPrice || price != decimal.Truncate(price))
        {
            errors["price"] = [$"Give a price in whole shillings, from 1 to {MaxPrice:N0}."];
        }

        var length = PlanDuration.Parse(duration);
        if (length is null)
        {
            errors["duration"] = ["Choose a length: 1 to 72 hours, 1 to 90 days, 1 to 52 weeks, 1 to 24 months or 1 to 3 years."];
        }

        var grants = Normalise(entitlements ?? [], out var problem);
        if (problem is not null)
        {
            errors["entitlements"] = [problem];
        }

        if (sortOrder is < 0 or > 1000)
        {
            errors["sortOrder"] = ["Give a position from 0 to 1000."];
        }

        if (errors.Count == 0)
        {
            Name = trimmedName;
            Description = text;
            Price = price;
            Duration = length!.Value;
            Entitlements = grants.AsReadOnly();
            SortOrder = sortOrder;
        }

        return errors;
    }

    private List<PlanEntitlement> Normalise(IReadOnlyList<PlanEntitlement> entitlements, out string? problem)
    {
        problem = null;
        if (entitlements.Count is 0 or > MaxEntitlements)
        {
            problem = $"A plan grants from 1 to {MaxEntitlements} things.";
            return [];
        }

        var result = new List<PlanEntitlement>();
        foreach (var e in entitlements)
        {
            var key = e?.Key?.Trim() ?? string.Empty;
            if (!EntitlementCatalogue.Kinds.TryGetValue(key, out var kind))
            {
                problem = $"\"{key}\" isn't something a plan can grant.";
                return [];
            }

            if (kind.Audience != Audience)
            {
                problem = $"\"{key}\" can't be granted by a {Audience.ToString().ToLowerInvariant()} plan.";
                return [];
            }

            if (result.Any(r => r.Key == key))
            {
                problem = $"\"{key}\" is listed twice.";
                return [];
            }

            int? quantity = null;
            if (kind.Counted)
            {
                if (e!.Quantity is not { } q || q < 1 || q > MaxQuantity)
                {
                    problem = $"Give how many for \"{key}\", from 1 to {MaxQuantity}.";
                    return [];
                }

                quantity = q;
            }

            IReadOnlyList<int>? grades = null;
            if (kind.GradeScoped && e!.Grades is { Count: > 0 } g)
            {
                if (g.Any(x => x is < 1 or > 12))
                {
                    problem = "Grades run from 1 to 12.";
                    return [];
                }

                grades = g.Distinct().Order().ToList();
            }

            result.Add(new PlanEntitlement(key, quantity, grades));
        }

        return result;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,38}[a-z0-9]$")]
    private static partial Regex CodePattern();
}
