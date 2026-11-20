namespace Phronesis.Infrastructure.Persistence;

/// <summary>
/// One PostgreSQL schema per module (target architecture §4.3). Each module's entity configurations
/// call <c>ToTable(name, Schemas.X)</c>; tables are snake_case and plural.
/// </summary>
internal static class Schemas
{
    public const string Identity = "identity";
    public const string Access = "access";
    public const string Org = "org";
    public const string People = "people";
    public const string Teachers = "teachers";
    public const string Compliance = "compliance";
    public const string Academic = "academic";
    public const string Content = "content";
    public const string Media = "media";
    public const string Learning = "learning";
    public const string Assessment = "assessment";
    public const string Commerce = "commerce";
    public const string Payments = "payments";
    public const string Classes = "classes";
    public const string Booking = "booking";
    public const string Store = "store";
    public const string Collab = "collab";
    public const string Comms = "comms";
    public const string Support = "support";
    public const string Safeguarding = "safeguarding";
    public const string Admin = "admin";
    public const string Audit = "audit";
    public const string Outbox = "outbox";

    /// <summary>Owned by Hangfire; created by its storage, not by EF migrations.</summary>
    public const string Jobs = "jobs";
}
