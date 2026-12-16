using Phronesis.Domain.Compliance;

namespace Phronesis.Domain.Tests.Compliance;

public sealed class DataRequestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private static DataRequest Approved()
    {
        var request = DataRequest.ForDeletion(Guid.NewGuid(), Guid.NewGuid(), " Leaving ", Now);
        request.Approve(null, Guid.NewGuid(), Now).IsSuccess.ShouldBeTrue();
        return request;
    }

    [Fact]
    public void A_failing_deletion_goes_back_to_staff_after_three_tries_with_nothing_removed()
    {
        var request = Approved();
        request.Reason.ShouldBe("Leaving");
        for (var i = 1; i <= DataRequest.MaxAttempts; i++)
        {
            request.Start(Now).ShouldBeTrue();
            request.Start(Now).ShouldBeFalse("it is being carried out");
            request.RunFailed(Now);
        }

        (request.Status, request.Problem).ShouldBe((DataRequestStatus.Requested, "The deletion failed and nothing was removed. Approve it again, or ask for technical help."));
        request.Approve(null, Guid.NewGuid(), Now).IsSuccess.ShouldBeTrue();
        request.Start(Now).ShouldBeTrue("the tries start again");
    }

    [Fact]
    public void Once_the_details_are_gone_it_is_taken_up_again_until_the_files_are_too()
    {
        var request = Approved();
        request.Start(Now);
        request.Erased(["a", "b", "a"], "amina@example.test", Now);
        (request.FilesToDelete.Count, request.Reason).ShouldBe((2, null));
        var at = Now;
        for (var i = 0; i < 10; i++)
        {
            request.RunFailed(at);
            request.Status.ShouldBe(DataRequestStatus.Running);
            request.Start(at).ShouldBeFalse("it waits a while");
            at += DataRequest.StalledAfter;
            request.Start(at).ShouldBeTrue();
        }

        request.DeletionDone(at);
        (request.Status, request.FarewellEmail, request.FilesToDelete.Count).ShouldBe((DataRequestStatus.Completed, null, 0));
    }

    [Fact]
    public void A_copy_that_keeps_failing_is_given_up_and_the_person_told()
    {
        var request = DataRequest.ForCopy(Guid.NewGuid(), Now);
        for (var i = 1; i <= DataRequest.MaxAttempts; i++)
        {
            request.Start(Now).ShouldBeTrue();
            request.RunFailed(Now);
        }

        request.Status.ShouldBe(DataRequestStatus.Failed);
        request.DomainEvents.OfType<DataRequestChanged>().ShouldHaveSingleItem().Status.ShouldBe(DataRequestStatus.Failed);
    }

    [Fact]
    public void Only_a_waiting_request_is_decided_and_a_deletion_needs_its_details_removed_first()
    {
        var request = Approved();
        request.Refuse("No", Guid.NewGuid(), Now).Error.ShouldBe(DataRequestErrors.NotWaiting);
        request.Withdraw(Now).Error.ShouldBe(DataRequestErrors.NotWaiting);
        request.Start(Now);
        Should.Throw<InvalidOperationException>(() => request.DeletionDone(Now));
        request.Expire(Now).ShouldBeNull("only copies expire");
    }
}
