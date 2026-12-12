using Phronesis.Domain.Commerce;

namespace Phronesis.Domain.Tests.Commerce;

public sealed class StoreDownloadPolicyTests
{
    [Fact]
    public void A_link_opened_again_from_the_same_place_is_fine()
    {
        StoreDownloadPolicy.Assess([], "10.0.0.1", 0).Value.ShouldBe(StoreDownloadConcern.None);
        StoreDownloadPolicy.Assess(["10.0.0.1", "10.0.0.1"], "10.0.0.1", 2).Value.ShouldBe(StoreDownloadConcern.None);
    }

    [Fact]
    public void A_second_place_is_flagged_and_a_third_refused()
    {
        StoreDownloadPolicy.Assess(["10.0.0.1"], "10.0.0.2", 1).Value.ShouldBe(StoreDownloadConcern.SharedLink);
        StoreDownloadPolicy.Assess(["10.0.0.1", "10.0.0.2"], "10.0.0.2", 2).Value.ShouldBe(StoreDownloadConcern.None, "already seen there");
        StoreDownloadPolicy.Assess(["10.0.0.1", "10.0.0.2"], "10.0.0.3", 2).Error.ShouldBe(StoreDownloadPolicy.LinkShared);
    }

    [Fact]
    public void Unknown_addresses_are_never_counted_as_new_places()
    {
        StoreDownloadPolicy.Assess([null, "10.0.0.1", "10.0.0.2"], null, 3).Value.ShouldBe(StoreDownloadConcern.None);
    }

    [Fact]
    public void Many_openings_within_an_hour_are_flagged_but_served()
    {
        StoreDownloadPolicy.Assess([], "10.0.0.1", StoreDownloadPolicy.BurstPerHour - 1).Value.ShouldBe(StoreDownloadConcern.None);
        StoreDownloadPolicy.Assess([], "10.0.0.1", StoreDownloadPolicy.BurstPerHour).Value.ShouldBe(StoreDownloadConcern.Burst);
    }
}
