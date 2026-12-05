using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Domain.Content;

namespace Phronesis.Application.Tests.Content;

/// <summary>Who may open how much of a published resource (D-026), including premium holders, who arrive with plans in Phase 7.</summary>
public sealed class ResourceAccessPolicyTests
{
    private static readonly Guid Author = Guid.CreateVersion7();

    private sealed class Viewer(Guid? id, params string[] permissions) : ICurrentUser
    {
        public Guid? UserId => id;

        public Guid? SessionId => id is null ? null : Guid.CreateVersion7();

        public bool IsAuthenticated => id is not null;

        public IReadOnlySet<string> Roles => new HashSet<string>();

        public IReadOnlySet<string> Permissions => permissions.ToHashSet();

        public bool HasPermission(string permission) => permissions.Contains(permission);
    }

    private sealed class Holdings(params Guid[] premium) : IEntitlements
    {
        public Task<bool> HoldsAsync(Guid userId, string key, IReadOnlyCollection<int>? grades, CancellationToken cancellationToken) =>
            Task.FromResult(key == EntitlementKeys.Premium && premium.Contains(userId));
    }

    private static Task<AccessDecision?> Decide(ICurrentUser viewer, IEntitlements holdings, AccessLevel level, int? pages = null, int? seconds = null) =>
        new ResourceAccessPolicy(viewer, holdings).DecideAsync(level, Author, [7], pages, seconds, CancellationToken.None);

    [Fact]
    public async Task A_premium_holder_opens_premium_resources_in_full()
    {
        var learner = Guid.CreateVersion7();

        var decision = await Decide(new Viewer(learner), new Holdings(learner), AccessLevel.Premium, pages: 2);

        decision.ShouldNotBeNull();
        (decision.Mode, decision.Reason).ShouldBe((AccessMode.Full, AccessReason.Entitled));
        decision.PreviewPages.ShouldBeNull("a full view has no preview limit");
    }

    [Fact]
    public async Task Without_premium_only_the_preview_opens_or_nothing()
    {
        var learner = Guid.CreateVersion7();

        var video = await Decide(new Viewer(learner), new Holdings(), AccessLevel.Premium, seconds: 90);
        (video!.Mode, video.Reason, video.PreviewSeconds).ShouldBe((AccessMode.Preview, AccessReason.NotEntitled, 90));

        var paper = await Decide(new Viewer(null), new Holdings(), AccessLevel.Premium);
        (paper!.Mode, paper.Reason).ShouldBe((AccessMode.Locked, AccessReason.SignInRequired));
    }

    [Fact]
    public async Task Free_opens_for_everyone_and_staff_only_for_staff_and_the_author()
    {
        (await Decide(new Viewer(null), new Holdings(), AccessLevel.Free))!.Mode.ShouldBe(AccessMode.Full);
        (await Decide(new Viewer(Guid.CreateVersion7()), new Holdings(), AccessLevel.StaffOnly)).ShouldBeNull();
        (await Decide(new Viewer(Guid.CreateVersion7(), Permissions.Content.Review), new Holdings(), AccessLevel.StaffOnly))!.Reason.ShouldBe(AccessReason.Staff);
        (await Decide(new Viewer(Author), new Holdings(), AccessLevel.StaffOnly))!.Reason.ShouldBe(AccessReason.Author);
    }
}
