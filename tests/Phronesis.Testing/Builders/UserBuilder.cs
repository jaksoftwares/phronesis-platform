using Phronesis.Domain.Identity;

namespace Phronesis.Testing.Builders;

/// <summary>Entry point for test data builders: <c>A.User().Suspended().Build()</c>.</summary>
public static class A
{
    public static UserBuilder User() => new();
}

/// <summary>
/// Builds valid users through the domain's own methods, so a built user is always in a state the
/// application could really reach. Defaults: unique email, active.
/// </summary>
public sealed class UserBuilder
{
    public static readonly DateTimeOffset DefaultTime = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid StaffActor = Guid.Parse("01900000-0000-7000-8000-000000000001");

    private string _email = $"user-{Guid.NewGuid():N}@example.test";
    private string _displayName = "Test Person";
    private AccountStatus _status = AccountStatus.Active;
    private DateTimeOffset _at = DefaultTime;

    public UserBuilder WithEmail(string email)
    {
        _email = email;
        return this;
    }

    public UserBuilder WithDisplayName(string displayName)
    {
        _displayName = displayName;
        return this;
    }

    public UserBuilder At(DateTimeOffset at)
    {
        _at = at;
        return this;
    }

    public UserBuilder Pending() => WithStatus(AccountStatus.PendingVerification);

    public UserBuilder Suspended() => WithStatus(AccountStatus.Suspended);

    public UserBuilder Deactivated() => WithStatus(AccountStatus.Deactivated);

    public UserBuilder WithStatus(AccountStatus status)
    {
        _status = status;
        return this;
    }

    public User Build()
    {
        var user = Domain.Identity.User.Create(_email, _displayName, _at).Value;
        switch (_status)
        {
            case AccountStatus.PendingVerification:
                break;
            case AccountStatus.Active:
                user.VerifyEmail(_at);
                break;
            case AccountStatus.Suspended:
                user.VerifyEmail(_at);
                user.Suspend("Test suspension", StaffActor, _at);
                break;
            case AccountStatus.Deactivated:
                user.VerifyEmail(_at);
                user.Deactivate("Test deactivation", StaffActor, _at);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(_status), _status, null);
        }

        user.ClearDomainEvents();
        return user;
    }
}
