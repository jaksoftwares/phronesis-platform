using Phronesis.Domain.Common;
using Phronesis.Domain.Content;

namespace Phronesis.Domain.Tests.Content;

public sealed class ResourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    private static ResourceLicence Original => ResourceLicence.Create(LicenceType.PhronesisOriginal, "Phronesis", null, null).Value;

    private static readonly ResourceFile Pdf = new("resources/2026/12/a.pdf", "cells.pdf", 1024, new string('a', 64), 4);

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
        resource.Archive(Now).IsSuccess.ShouldBeTrue();

        resource.Status.ShouldBe(ResourceStatus.Archived);
        resource.Describe(ResourceType.Notes, "Again", null).Error.ShouldBe(ResourceErrors.NotEditable);
        resource.Classify([7], [], [], [], []).Error.ShouldBe(ResourceErrors.NotEditable);
        resource.SetLicence(Original).Error.ShouldBe(ResourceErrors.NotEditable);
        resource.Archive(Now).Error.ShouldBe(ResourceErrors.NotEditable);
    }

    [Fact]
    public void An_online_assessments_resource_keeps_its_kind_but_can_be_renamed()
    {
        var resource = Resource.Draft(Guid.CreateVersion7(), ResourceType.TopicalQuestions, "Mixtures: check yourself", null, Original, Now).Value;
        resource.LinkAssessment(Guid.CreateVersion7()).IsSuccess.ShouldBeTrue();

        var changed = resource.Describe(ResourceType.Video, "Mixtures: check yourself", null);

        changed.Error.ShouldBeOfType<ValidationError>().Errors.Keys.ShouldBe(["type"]);
        resource.Type.ShouldBe(ResourceType.TopicalQuestions);
        resource.Describe(ResourceType.TopicalQuestions, "Mixtures and compounds: check yourself", null).IsSuccess.ShouldBeTrue();
    }

    private static Resource Approved(out Guid author, out Guid reviewer)
    {
        var resource = Draft();
        author = resource.AuthorUserId;
        reviewer = Guid.CreateVersion7();
        resource.Classify([7], ["mathematics"], [], [], []).IsSuccess.ShouldBeTrue();
        resource.AttachFile(Pdf, Now).IsSuccess.ShouldBeTrue();
        resource.Submit(author, null, Now).IsSuccess.ShouldBeTrue();
        resource.StartReview(reviewer, Now).IsSuccess.ShouldBeTrue();
        resource.SetChecks(reviewer, Enum.GetValues<ContentCheck>()).IsSuccess.ShouldBeTrue();
        resource.Approve(reviewer, null, Now).IsSuccess.ShouldBeTrue();
        return resource;
    }

    [Fact]
    public void Only_the_author_submits_and_the_version_keeps_what_was_submitted()
    {
        var resource = Draft();
        resource.Classify([7], ["mathematics"], [], [], ["fractions"]).IsSuccess.ShouldBeTrue();
        resource.Submit(resource.AuthorUserId, null, Now).Error.ShouldBeOfType<ValidationError>("a document is needed first");
        resource.AttachFile(Pdf, Now).IsSuccess.ShouldBeTrue();

        resource.Submit(Guid.CreateVersion7(), null, Now).Error.ShouldBe(ResourceErrors.NotAuthor);
        resource.Submit(resource.AuthorUserId, "First", Now).IsSuccess.ShouldBeTrue();

        resource.Working.Title.ShouldBe("Cells");
        resource.Working.Grades.ShouldBe([7]);
        resource.Working.Tags.ShouldBe(["fractions"]);
        resource.Describe(ResourceType.Notes, "Changed after submitting", null).Error.ShouldBe(ResourceErrors.NotEditable);
    }

    [Fact]
    public void A_scheduled_version_is_published_only_when_due_and_replaces_the_live_one()
    {
        var resource = Approved(out var author, out var reviewer);
        var publisher = Guid.CreateVersion7();
        resource.Publish(publisher, Now).IsSuccess.ShouldBeTrue();
        resource.DomainEvents.OfType<ResourcePublished>().Single().Version.ShouldBe(1);

        resource.StartNewVersion(author, Now).IsSuccess.ShouldBeTrue();
        resource.Working.File.ShouldBe(Pdf, "a new version starts from the live document");
        resource.Submit(author, "Second", Now).IsSuccess.ShouldBeTrue();
        resource.StartReview(reviewer, Now).IsSuccess.ShouldBeTrue();
        resource.SetChecks(reviewer, Enum.GetValues<ContentCheck>()).IsSuccess.ShouldBeTrue();
        resource.Approve(reviewer, null, Now).IsSuccess.ShouldBeTrue();
        resource.Schedule(publisher, Now.AddHours(1), Now).IsSuccess.ShouldBeTrue();

        resource.PublishIfDue(Now.AddMinutes(59)).ShouldBeFalse();
        resource.PublishedVersion.ShouldBe(1);
        resource.PublishIfDue(Now.AddHours(1)).ShouldBeTrue();
        resource.PublishedVersion.ShouldBe(2);
        resource.Versions.Select(v => v.Status).ShouldBe([VersionStatus.Superseded, VersionStatus.Published]);
        resource.Working.PublishedBy.ShouldBe(publisher);
    }

    [Theory]
    [InlineData(ExamKind.PastPaper, 2024, null, true)]
    [InlineData(ExamKind.PastPaper, 1989, null, false)]
    [InlineData(ExamKind.PastPaper, 2028, null, false)]
    [InlineData(ExamKind.Mock, 2024, null, false)]
    [InlineData(ExamKind.Mock, 2024, "Kiambu Zone", true)]
    public void Exam_details_have_a_sensible_year_and_say_who_set_mocks(ExamKind kind, int year, string? source, bool valid) =>
        ExamDetails.Create(kind, year, null, 1, 150, 100, source, Now).IsSuccess.ShouldBe(valid);

    [Fact]
    public void Marking_schemes_are_always_staff_only()
    {
        var scheme = Resource.Draft(Guid.CreateVersion7(), ResourceType.MarkingScheme, "Answers", null, Original, Now).Value;

        scheme.Access.ShouldBe(AccessLevel.StaffOnly);
        scheme.SetAccess(AccessLevel.Premium, null).Error.ShouldBeOfType<ValidationError>();
        scheme.LinkMarkingScheme(Guid.CreateVersion7()).Error.ShouldBeOfType<ValidationError>("only papers link to a marking scheme");
    }
}
