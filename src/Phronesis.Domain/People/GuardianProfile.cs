using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

/// <summary>A parent or guardian. Links to learners (with consent) arrive in slice 3.2.</summary>
public sealed class GuardianProfile : AggregateRoot
{
    private GuardianProfile()
    {
    }

    private GuardianProfile(Guid userId) => UserId = userId;

    public Guid UserId { get; private set; }

    /// <summary>Official county code, 1 to 47.</summary>
    public int CountyCode { get; private set; }

    /// <summary>In international form, e.g. <c>+254712345678</c>. Used for M-PESA payments later.</summary>
    public string PhoneNumber { get; private set; } = string.Empty;

    public static Result<GuardianProfile> Create(Guid userId, int countyCode, string phoneNumber)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A guardian profile belongs to an account.", nameof(userId));
        }

        var profile = new GuardianProfile(userId);
        var updated = profile.Update(countyCode, phoneNumber);
        return updated.IsFailure ? updated.Error : profile;
    }

    public Result Update(int countyCode, string phoneNumber)
    {
        var phone = KenyanPhoneNumber.Normalize(phoneNumber);
        if (phone is null)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["phoneNumber"] = ["Enter a Kenyan mobile number, e.g. 0712 345 678."],
            }));
        }

        CountyCode = countyCode;
        PhoneNumber = phone;
        return Result.Success();
    }
}
