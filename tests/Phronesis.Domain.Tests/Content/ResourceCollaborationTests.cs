using Phronesis.Domain.Content;

namespace Phronesis.Domain.Tests.Content;

public sealed class ResourceCollaborationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);

    private static readonly Guid Lead = Guid.CreateVersion7();

    private static Resource Draft() =>
        Resource.Draft(Lead, ResourceType.Notes, "Cells", null, ResourceLicence.Create(LicenceType.PhronesisOriginal, "Phronesis", null, null).Value, Now).Value;

    [Fact]
    public void A_co_author_works_on_the_resource_and_is_announced()
    {
        var resource = Draft();
        var helper = Guid.CreateVersion7();

        resource.AddCoAuthor(helper, Lead, Now).IsSuccess.ShouldBeTrue();

        resource.IsCoAuthor(helper).ShouldBeTrue();
        resource.IsWorkedOnBy(helper).ShouldBeTrue();
        resource.IsWorkedOnBy(Lead).ShouldBeTrue();
        resource.IsWorkedOnBy(Guid.CreateVersion7()).ShouldBeFalse();
        resource.DomainEvents.OfType<ResourceCoAuthorAdded>().Single().UserId.ShouldBe(helper);
    }

    [Fact]
    public void The_lead_author_twice_or_too_many_co_authors_are_refused()
    {
        var resource = Draft();
        resource.AddCoAuthor(Lead, Lead, Now).Error!.Code.ShouldBe("content.already_author");

        var helper = Guid.CreateVersion7();
        resource.AddCoAuthor(helper, Lead, Now);
        resource.AddCoAuthor(helper, Lead, Now).Error!.Code.ShouldBe("content.already_co_author");

        for (var i = 1; i < Resource.MaxCoAuthors; i++)
        {
            resource.AddCoAuthor(Guid.CreateVersion7(), Lead, Now).IsSuccess.ShouldBeTrue();
        }

        resource.AddCoAuthor(Guid.CreateVersion7(), Lead, Now).Error!.Code.ShouldBe("content.co_author_limit");
    }

    [Fact]
    public void A_co_author_can_leave_and_then_no_longer_works_on_it()
    {
        var resource = Draft();
        var helper = Guid.CreateVersion7();
        resource.AddCoAuthor(helper, Lead, Now);

        resource.RemoveCoAuthor(helper).IsSuccess.ShouldBeTrue();

        resource.IsWorkedOnBy(helper).ShouldBeFalse();
        resource.RemoveCoAuthor(helper).Error!.Code.ShouldBe("content.not_co_author");
    }

    [Fact]
    public void Archived_resources_take_no_co_authors()
    {
        var resource = Draft();
        resource.Archive(Now);

        resource.AddCoAuthor(Guid.CreateVersion7(), Lead, Now).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void Only_the_lead_author_sends_it_for_review()
    {
        var resource = Draft();
        var helper = Guid.CreateVersion7();
        resource.AddCoAuthor(helper, Lead, Now);

        resource.Submit(helper, null, Now).Error.ShouldBe(ResourceErrors.NotAuthor);
    }

    [Fact]
    public void Nobody_both_writes_and_reviews_a_resource()
    {
        var resource = Draft();
        var (helper, reviewer) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        resource.AddCoAuthor(helper, Lead, Now);
        resource.Classify([7], ["mathematics"], [], [], []).IsSuccess.ShouldBeTrue();
        resource.AttachFile(new ResourceFile("resources/2026/12/a.pdf", "cells.pdf", 1024, new string('a', 64), 4), Now).IsSuccess.ShouldBeTrue();
        resource.Submit(Lead, null, Now).IsSuccess.ShouldBeTrue();

        resource.StartReview(helper, Now).Error.ShouldBe(ResourceErrors.OwnResource);

        resource.StartReview(reviewer, Now).IsSuccess.ShouldBeTrue();
        resource.AddCoAuthor(reviewer, Lead, Now).Error!.Code.ShouldBe("content.reviewing");
    }

    [Fact]
    public void A_contribution_keeps_the_action_within_its_column()
    {
        var contribution = ResourceContribution.Record(Guid.CreateVersion7(), Lead, new string('x', 100), 2, Now);

        contribution.Action.Length.ShouldBe(ResourceContribution.MaxActionLength);
        contribution.Version.ShouldBe(2);
    }
}
