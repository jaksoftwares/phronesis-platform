using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Application.Features;

public sealed record FeatureFlagResponse(string Key, string Name, int Phase, bool Enabled, Guid? ChangedBy, DateTimeOffset? ChangedAt);

/// <summary>Staff console: every flag with its state.</summary>
public sealed record ListFeatureFlags : IQuery<IReadOnlyList<FeatureFlagResponse>>;

internal sealed class ListFeatureFlagsHandler(IFeatureFlagRepository flags) : IQueryHandler<ListFeatureFlags, IReadOnlyList<FeatureFlagResponse>>
{
    public async Task<Result<IReadOnlyList<FeatureFlagResponse>>> Handle(ListFeatureFlags query, CancellationToken cancellationToken)
    {
        var stored = (await flags.ListAsync(cancellationToken)).ToDictionary(f => f.Key, StringComparer.Ordinal);
        IReadOnlyList<FeatureFlagResponse> result = Features.All
            .Select(f => stored.TryGetValue(f.Key, out var s)
                ? new FeatureFlagResponse(f.Key, f.Name, f.Phase, s.Enabled, s.ChangedBy, s.ChangedAt)
                : new FeatureFlagResponse(f.Key, f.Name, f.Phase, false, null, null))
            .ToList();
        return Result.Success(result);
    }
}

/// <summary>Public: the keys of released modules, from which the web app builds its navigation.</summary>
public sealed record GetEnabledFeatures : IQuery<IReadOnlyList<string>>;

internal sealed class GetEnabledFeaturesHandler(IFeatureFlags flags) : IQueryHandler<GetEnabledFeatures, IReadOnlyList<string>>
{
    public async Task<Result<IReadOnlyList<string>>> Handle(GetEnabledFeatures query, CancellationToken cancellationToken)
    {
        var enabled = await flags.EnabledAsync(cancellationToken);
        IReadOnlyList<string> keys = Features.All.Select(f => f.Key).Where(enabled.Contains).ToList();
        return Result.Success(keys);
    }
}

[Audited("admin.feature_flags.set")]
public sealed record SetFeatureFlag(string Key, bool Enabled) : ICommand<FeatureFlagResponse>;

internal sealed class SetFeatureFlagValidator : AbstractValidator<SetFeatureFlag>
{
    public SetFeatureFlagValidator() =>
        RuleFor(c => c.Key).Must(k => Features.Find(k) is not null).WithMessage("Unknown feature.");
}

internal sealed class SetFeatureFlagHandler(
    IFeatureFlagRepository flags,
    IFeatureFlags cache,
    IAuditTrail audit,
    ICurrentUser user,
    IClock clock) : ICommandHandler<SetFeatureFlag, FeatureFlagResponse>
{
    public async Task<Result<FeatureFlagResponse>> Handle(SetFeatureFlag command, CancellationToken cancellationToken)
    {
        var feature = Features.Find(command.Key)!;
        var flag = await flags.FindAsync(command.Key, cancellationToken);
        if (flag is null)
        {
            return Error.NotFound("admin.feature_not_seeded", "This feature has not been set up yet. Run the seed command.");
        }

        var before = new { flag.Enabled };
        if (flag.Set(command.Enabled, user.RequiredUserId, clock.UtcNow))
        {
            audit.Record("admin.feature_flags.set", "FeatureFlag", flag.Key, before, new { flag.Enabled });
            cache.Invalidate();
        }

        return new FeatureFlagResponse(feature.Key, feature.Name, feature.Phase, flag.Enabled, flag.ChangedBy, flag.ChangedAt);
    }
}

/// <summary>Invalidates again after commit, so a reload racing the transaction cannot keep a stale value.</summary>
internal sealed class InvalidateFeatureCacheOnChange(IFeatureFlags cache) : IDomainEventHandler<Phronesis.Domain.Admin.FeatureFlagChanged>
{
    public Task Handle(Phronesis.Domain.Admin.FeatureFlagChanged domainEvent, CancellationToken cancellationToken)
    {
        cache.Invalidate();
        return Task.CompletedTask;
    }
}
