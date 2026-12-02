using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Domain.Tests.Content;

public sealed class ResourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private static ResourceLicence Original => ResourceLicence.Create(LicenceType.PhronesisOriginal, "Phronesis", null, null).Value;

    private static Resource Draft() => Resource.Draft(Guid.CreateVersion7(), ResourceType.Notes, " Cells ", null, Original, Now).Value;

    [Fact]
    public void A_draft_starts_at_version_1_with_a_trimmed_title()
    {
        var resource = Draft();

        resource.Title.ShouldBe("Cells");
        resource.Status.ShouldBe(ResourceStatus.Draft);
        resource.Versions.Select(v => v.Number).ShouldBe([1]);
        resource.Versions[0].CreatedAt.ShouldBe(Now);
        resource.Reference.ShouldBeEmpty("the number comes from the database on first save");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_title_is_required(string title) =>
        Resource.Draft(Guid.CreateVersion7(), ResourceType.Notes, title, null, Original, Now).Error.ShouldBeOfType<ValidationError>();

    [Fact]
    public void Tags_are_lower_case_single_spaced_and_unique()
    {
        var resource = Draft();

        resource.Classify([8, 7, 7], ["mathematics"], [], [], ["Past Papers", "past  papers", " ", "KCSE-2025"]).IsSuccess.ShouldBeTrue();

        resource.Grades.ShouldBe([7, 8]);
        resource.Tags.ShouldBe(["past papers", "kcse-2025"]);
    }

    [Fact]
    public void Classification_has_limits_and_tags_have_a_format()
    {
        var resource = Draft();

        resource.Classify(Enumerable.Range(1, Resource.MaxGrades + 1), [], [], [], []).Error.ShouldBeOfType<ValidationError>();
        resource.Classify([], [], [], [], ["<script>"]).Error.ShouldBeOfType<ValidationError>();
        resource.Classify([], [], [Guid.Empty], [], []).Error.ShouldBeOfType<ValidationError>();
        resource.Tags.ShouldBeEmpty("a refused classification changes nothing");
    }

    [Theory]
    [InlineData(LicenceType.ThirdPartyLicence, null, false)]
    [InlineData(LicenceType.ThirdPartyLicence, "Letter of 14 Nov 2026", true)]
    [InlineData(LicenceType.OpenLicence, null, false)]
    [InlineData(LicenceType.OpenLicence, "CC BY 4.0", true)]
    [InlineData(LicenceType.ContributorLicence, null, true)]
    public void Third_party_and_open_licences_need_a_reference(LicenceType type, string? reference, bool valid) =>
        ResourceLicence.Create(type, "Rights Holder", reference, null).IsSuccess.ShouldBe(valid);

    [Fact]
    public void A_licence_names_who_holds_the_rights() =>
        ResourceLicence.Create(LicenceType.PhronesisOriginal, " ", null, null).Error.ShouldBeOfType<ValidationError>();

    [Fact]
    public void An_archived_draft_cannot_be_changed()
    {
        var resource = Draft();
        resource.Archive().IsSuccess.ShouldBeTrue();

        resource.Status.ShouldBe(ResourceStatus.Archived);
        resource.Describe(ResourceType.Notes, "Again", null).Error.ShouldBe(ResourceErrors.NotEditable);
        resource.Classify([7], [], [], [], []).Error.ShouldBe(ResourceErrors.NotEditable);
        resource.SetLicence(Original).Error.ShouldBe(ResourceErrors.NotEditable);
        resource.Archive().Error.ShouldBe(ResourceErrors.NotEditable);
    }
}
