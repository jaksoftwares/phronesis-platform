using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Content;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Content;

namespace Phronesis.Infrastructure.Tests.Content;

/// <summary>The background publisher ends quietly when the host stops, instead of looking like a crash.</summary>
public sealed class ScheduledPublisherTests
{
    private sealed class Counting<TCommand> : ICommandHandler<TCommand, int>
        where TCommand : ICommand<int>
    {
        public int Runs { get; private set; }

        public Task<Result<int>> Handle(TCommand command, CancellationToken cancellationToken)
        {
            Runs++;
            return Task.FromResult(Result.Success(0));
        }
    }

    [Fact]
    public async Task It_runs_at_once_and_stops_cleanly_when_the_host_stops()
    {
        var publish = new Counting<PublishDueResources>();
        var videos = new Counting<RefreshVideosInProgress>();
        await using var provider = new ServiceCollection()
            .AddSingleton<ICommandHandler<PublishDueResources, int>>(publish)
            .AddSingleton<ICommandHandler<RefreshVideosInProgress, int>>(videos)
            .BuildServiceProvider();
        using var publisher = new ScheduledPublisher(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduledPublisher>.Instance);

        await publisher.StartAsync(CancellationToken.None);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await publisher.StopAsync(CancellationToken.None);

        (publish.Runs, videos.Runs).ShouldBe((1, 1), "the first round runs straight away, then once a minute");
        (publisher.ExecuteTask is not null).ShouldBeTrue();
        publisher.ExecuteTask!.Status.ShouldBe(TaskStatus.RanToCompletion, "stopping is a normal end, not a cancellation or a failure");
    }
}
