using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Phronesis.Application.Abstractions;

namespace Phronesis.Infrastructure.Persistence.Auditing;

/// <summary>
/// Adds audit entries to the current DbContext; they commit (or roll back) with the command's transaction.
/// Snapshots are redacted: any property whose name suggests a secret is replaced before it is stored.
/// </summary>
internal sealed partial class EfAuditTrail(
    PhronesisDbContext db,
    ICurrentUser currentUser,
    IRequestContext request,
    IClock clock) : IAuditTrail
{
    /// <summary>Choices are stored by name: people read these, and a number would change meaning if the choices did.</summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public bool HasEntries { get; private set; }

    public void Record(string action, string? targetType = null, string? targetId = null, object? before = null, object? after = null)
    {
        db.AuditEntries.Add(new AuditEntry
        {
            Id = Guid.CreateVersion7(),
            OccurredAt = clock.UtcNow,
            ActorUserId = currentUser.UserId,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Before = Redact(before),
            After = Redact(after),
            IpAddress = request.IpAddress,
            CorrelationId = request.CorrelationId,
        });
        HasEntries = true;
    }

    internal static string? Redact(object? snapshot)
    {
        if (snapshot is null)
        {
            return null;
        }

        var node = JsonSerializer.SerializeToNode(snapshot, Json);
        RedactNode(node);
        return node?.ToJsonString();
    }

    private static void RedactNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(p => p.Key).ToList())
                {
                    if (SensitiveName().IsMatch(key))
                    {
                        obj[key] = "[redacted]";
                    }
                    else
                    {
                        RedactNode(obj[key]);
                    }
                }

                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    RedactNode(item);
                }

                break;
        }
    }

    [GeneratedRegex("password|secret|token|key|hash|otp|pin|recovery", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveName();
}
