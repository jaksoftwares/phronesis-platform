using Phronesis.Domain.Common;

namespace Phronesis.Domain.Commerce;

/// <summary>
/// How quickly finance checks a reported payment (O-09): within 4 working hours. Working hours are Monday to
/// Friday, 08:00 to 17:00 East Africa Time. Public holidays are not yet known to the system and count as working days.
/// </summary>
public static class PaymentSla
{
    public static readonly TimeSpan Target = TimeSpan.FromHours(4);

    public static DateTimeOffset CheckBy(DateTimeOffset submittedAt) => WorkingHours.Add(submittedAt, Target);
}
