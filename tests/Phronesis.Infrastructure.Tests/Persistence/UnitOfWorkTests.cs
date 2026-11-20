using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Time.Testing;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Infrastructure.Persistence;
using Phronesis.Infrastructure.Persistence.Auditing;
using Phronesis.Infrastructure.Persistence.Interceptors;
using Phronesis.Infrastructure.Time;
using Phronesis.Testing;

namespace Phronesis.Infrastructure.Tests.Persistence;

public sealed class Widget : AggregateRoot
{
    private Widget() { }

    public Widget(string name, DateTimeOffset now)
    {
        Name = name;
        Raise(new WidgetCreated(Id, name, now));
    }

    public string Name { get; private set; } = string.Empty;

    public void Rename(string name) => Name = name;
}

public sealed record WidgetCreated(Guid WidgetId, string Name, DateTimeOffset At) : DomainEvent(At);

/// <summary>Adds a test-only aggregate to the real model; used with EnsureCreated on a separate database.</summary>
internal sealed class WidgetModelCustomizer(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
{
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        modelBuilder.Entity<Widget>(b =>
        {
            b.ToTable("widgets", "test_support");
            b.Property(w => w.Id).ValueGeneratedNever();
            b.Property(w => w.Name).HasMaxLength(50);
            b.Ignore(w => w.DomainEvents);
        });
    }
}

internal sealed class FakeRequest : IRequestContext
{
    public string CorrelationId => "corr-123";

    public string? IpAddress => "203.0.113.7";

    public string? UserAgent => "Tests/1.0";
}

internal sealed class FakeUser(Guid? id) : ICurrentUser
{
    public Guid? UserId => id;

    public Guid? SessionId => null;

    public bool IsAuthenticated => id is not null;

    public IReadOnlySet<string> Roles => new HashSet<string>();

    public IReadOnlySet<string> Permissions => new HashSet<string>();

    public bool HasPermission(string permission) => false;
}

public sealed class UnitOfWorkTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
    private static string? _connectionString;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly FakeTimeProvider _time = new(Start);
    private readonly Guid _actor = Guid.CreateVersion7();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await Gate.WaitAsync(Ct);
        try
        {
            if (_connectionString is null)
            {
                _connectionString = await postgres.CreateDatabaseAsync("uow_tests");
                await using var db = NewContext();
                await db.Database.EnsureCreatedAsync(Ct);
            }
        }
        finally
        {
            Gate.Release();
        }

        await using var cleanup = NewContext();
        await cleanup.Database.ExecuteSqlRawAsync("TRUNCATE test_support.widgets, outbox.messages, audit.entries", Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private PhronesisDbContext NewContext()
    {
        var clock = new SystemClock(_time);
        var options = new DbContextOptionsBuilder<PhronesisDbContext>();
        PersistenceSetup.Configure(options, _connectionString!);
        options.ReplaceService<IModelCustomizer, WidgetModelCustomizer>()
            .AddInterceptors(new TimestampsInterceptor(clock), new OutboxInterceptor(new FakeRequest()));
        return new PhronesisDbContext(options.Options);
    }

    private (PhronesisDbContext Db, EfUnitOfWork Uow, EfAuditTrail Audit) NewScope()
    {
        var db = NewContext();
        return (db, new EfUnitOfWork(db), new EfAuditTrail(db, new FakeUser(_actor), new FakeRequest(), new SystemClock(_time)));
    }

    [Fact]
    public async Task Commit_sets_timestamps_and_writes_the_outbox_in_the_same_transaction()
    {
        var (db, uow, _) = NewScope();
        await using (db)
        {
            var widget = new Widget("Atlas", Start);
            var result = await uow.ExecuteInTransaction(_ =>
            {
                db.Add(widget);
                return Task.FromResult(Result.Success(widget.Id));
            }, Ct);

            result.IsSuccess.ShouldBeTrue();
            widget.DomainEvents.ShouldBeEmpty();
        }

        await using var check = NewContext();
        var saved = await check.Set<Widget>().SingleAsync(Ct);
        saved.CreatedAt.ShouldBe(Start);
        saved.UpdatedAt.ShouldBe(Start);

        var message = await check.OutboxMessages.SingleAsync(Ct);
        message.Type.ShouldBe(typeof(WidgetCreated).FullName);
        System.Text.Json.JsonDocument.Parse(message.Payload).RootElement.GetProperty("name").GetString().ShouldBe("Atlas");
        message.CorrelationId.ShouldBe("corr-123");
        message.ProcessedAt.ShouldBeNull();
    }

    [Fact]
    public async Task Updates_move_updated_at_but_never_created_at()
    {
        Guid id;
        var (db, uow, _) = NewScope();
        await using (db)
        {
            var widget = new Widget("Atlas", Start);
            id = widget.Id;
            await uow.ExecuteInTransaction(_ => { db.Add(widget); return Task.FromResult(Result.Success(0)); }, Ct);
        }

        _time.Advance(TimeSpan.FromHours(2));
        var (db2, uow2, _) = NewScope();
        await using (db2)
        {
            await uow2.ExecuteInTransaction(async ct =>
            {
                (await db2.Set<Widget>().SingleAsync(w => w.Id == id, ct)).Rename("Atlas II");
                return Result.Success(0);
            }, Ct);
        }

        await using var check = NewContext();
        var saved = await check.Set<Widget>().SingleAsync(Ct);
        saved.Name.ShouldBe("Atlas II");
        saved.CreatedAt.ShouldBe(Start);
        saved.UpdatedAt.ShouldBe(Start.AddHours(2));
    }

    [Fact]
    public async Task A_failed_result_persists_nothing()
    {
        var (db, uow, audit) = NewScope();
        await using (db)
        {
            var result = await uow.ExecuteInTransaction(_ =>
            {
                db.Add(new Widget("Ghost", Start));
                audit.Record("widgets.create");
                return Task.FromResult(Result.Failure<int>(Error.Conflict("widgets.taken", "Taken.")));
            }, Ct);

            result.IsFailure.ShouldBeTrue();
            db.ChangeTracker.Entries().ShouldBeEmpty();
        }

        await using var check = NewContext();
        (await check.Set<Widget>().CountAsync(Ct)).ShouldBe(0);
        (await check.OutboxMessages.CountAsync(Ct)).ShouldBe(0);
        (await check.AuditEntries.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task An_exception_rolls_back()
    {
        var (db, uow, _) = NewScope();
        await using (db)
        {
            await Should.ThrowAsync<InvalidOperationException>(() => uow.ExecuteInTransaction<int>(async ct =>
            {
                db.Add(new Widget("Ghost", Start));
                await db.SaveChangesAsync(ct);
                throw new InvalidOperationException("boom");
            }, Ct));
        }

        await using var check = NewContext();
        (await check.Set<Widget>().CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task Audit_entries_record_actor_and_context_and_redact_secrets()
    {
        var (db, uow, audit) = NewScope();
        await using (db)
        {
            await uow.ExecuteInTransaction(_ =>
            {
                audit.Record("staff.update", "StaffMember", "42",
                    before: new { Email = "a@example.com", PasswordHash = "x" },
                    after: new { Email = "b@example.com", Nested = new { ApiKey = "k" } });
                return Task.FromResult(Result.Success(0));
            }, Ct);
        }

        await using var check = NewContext();
        var entry = await check.AuditEntries.SingleAsync(Ct);
        entry.Action.ShouldBe("staff.update");
        entry.ActorUserId.ShouldBe(_actor);
        entry.IpAddress.ShouldBe("203.0.113.7");
        entry.CorrelationId.ShouldBe("corr-123");
        entry.OccurredAt.ShouldBe(Start);
        entry.Before.ShouldNotBeNull().ShouldNotContain("\"x\"");
        entry.Before.ShouldContain("[redacted]");
        entry.After.ShouldNotBeNull().ShouldNotContain("\"k\"");
        entry.After.ShouldContain("b@example.com");
    }
}
