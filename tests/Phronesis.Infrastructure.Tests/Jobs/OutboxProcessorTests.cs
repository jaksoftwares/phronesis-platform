using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Jobs;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Outbox;
using Phronesis.Infrastructure.Tests.Persistence;
using Phronesis.Infrastructure.Time;
using Phronesis.Testing;

namespace Phronesis.Infrastructure.Tests.Jobs;

public sealed record PaymentSubmittedForTest(Guid PaymentId, DateTimeOffset At) : DomainEvent(At);

public sealed class Received : List<Guid>;

internal sealed class RecordWidget(Received received) : IDomainEventHandler<WidgetCreated>
{
    public Task Handle(WidgetCreated domainEvent, CancellationToken cancellationToken)
    {
        received.Add(domainEvent.WidgetId);
        return Task.CompletedTask;
    }
}

internal sealed class AlwaysFails : IDomainEventHandler<PaymentSubmittedForTest>
{
    public Task Handle(PaymentSubmittedForTest domainEvent, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("SMTP unavailable");
}

[Collection(nameof(MainDatabase))]
public sealed class OutboxProcessorTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _time = new(Now);
    private readonly Received _received = [];
    private ServiceProvider _services = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await postgres.ResetAsync();
        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_received)
            .AddSingleton<IClock>(new SystemClock(_time))
            .AddSingleton(new EventTypeRegistry([typeof(OutboxProcessorTests).Assembly]))
            .AddDbContext<PhronesisDbContext>(o => PersistenceSetup.Configure(o, postgres.ConnectionString))
            .AddScoped<OutboxProcessor>()
            .AddScoped<IDomainEventHandler<WidgetCreated>, RecordWidget>()
            .AddScoped<IDomainEventHandler<PaymentSubmittedForTest>, AlwaysFails>()
            .BuildServiceProvider();
    }

    public async ValueTask DisposeAsync() => await _services.DisposeAsync();

    private async Task Enqueue(IDomainEvent e)
    {
        await using var db = postgres.CreateDbContext();
        db.OutboxMessages.Add(new OutboxMessage
        {
            Id = e.EventId,
            Type = e.GetType().FullName!,
            Payload = JsonSerializer.Serialize(e, e.GetType(), Phronesis.Infrastructure.Persistence.Interceptors.OutboxInterceptor.Json),
            OccurredAt = e.OccurredAt,
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<int> Dispatch()
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<OutboxProcessor>().DispatchBatchAsync(50, Ct);
    }

    private async Task<OutboxMessage> Row(Guid id)
    {
        await using var db = postgres.CreateDbContext();
        return await db.OutboxMessages.AsNoTracking().SingleAsync(m => m.Id == id, Ct);
    }

    [Fact]
    public async Task Delivers_events_to_their_handlers_once()
    {
        var created = new WidgetCreated(Guid.CreateVersion7(), "Atlas", Now);
        await Enqueue(created);

        (await Dispatch()).ShouldBe(1);
        (await Dispatch()).ShouldBe(0);

        _received.ShouldBe([created.WidgetId]);
        (await Row(created.EventId)).ProcessedAt.ShouldBe(Now);
    }

    [Fact]
    public async Task Failures_are_kept_with_the_error_and_retried_after_backoff()
    {
        var submitted = new PaymentSubmittedForTest(Guid.CreateVersion7(), Now);
        await Enqueue(submitted);

        await Dispatch();
        var failed = await Row(submitted.EventId);
        failed.ProcessedAt.ShouldBeNull();
        failed.Attempts.ShouldBe(1);
        failed.LastError.ShouldBe("InvalidOperationException: SMTP unavailable");
        failed.NextAttemptAt.ShouldBe(Now.AddSeconds(2));

        (await Dispatch()).ShouldBe(0, "not due yet");
        _time.Advance(TimeSpan.FromSeconds(3));
        (await Dispatch()).ShouldBe(1);
        (await Row(submitted.EventId)).Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task A_failing_message_does_not_block_others()
    {
        var bad = new PaymentSubmittedForTest(Guid.CreateVersion7(), Now);
        var good = new WidgetCreated(Guid.CreateVersion7(), "Atlas", Now.AddSeconds(1));
        await Enqueue(bad);
        await Enqueue(good);

        await Dispatch();

        _received.ShouldBe([good.WidgetId]);
        (await Row(good.EventId)).ProcessedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task Unknown_event_types_are_parked_not_lost()
    {
        await using (var db = postgres.CreateDbContext())
        {
            db.OutboxMessages.Add(new OutboxMessage { Id = Guid.CreateVersion7(), Type = "Removed.Event", Payload = "{}", OccurredAt = Now });
            await db.SaveChangesAsync(Ct);
        }

        await Dispatch();

        await using var check = postgres.CreateDbContext();
        var row = await check.OutboxMessages.SingleAsync(Ct);
        row.ProcessedAt.ShouldBeNull();
        row.LastError!.ShouldContain("Unknown event type");
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(5, 32)]
    [InlineData(20, 3600)]
    public void Backoff_grows_exponentially_and_caps_at_one_hour(int attempts, int seconds) =>
        OutboxProcessor.Backoff(attempts).ShouldBe(TimeSpan.FromSeconds(seconds));
}

/// <summary>Tests that reset the shared migrated database run one at a time.</summary>
[CollectionDefinition(nameof(MainDatabase))]
public sealed class MainDatabase;
