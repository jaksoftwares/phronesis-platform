using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Authorization;
using Phronesis.Application.Compliance;
using Phronesis.Application.Notifications;
using Phronesis.Application.Support;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Assessments;
using Phronesis.Infrastructure.Persistence;
using EmailAddress = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Infrastructure.Compliance;

internal sealed class DataRequestConfiguration : IEntityTypeConfiguration<DataRequest>
{
    public void Configure(EntityTypeBuilder<DataRequest> builder)
    {
        builder.ToTable("data_requests", Schemas.Compliance);
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.Reason).HasMaxLength(DataRequest.MaxReasonLength);
        builder.Property(r => r.RefusalReason).HasMaxLength(DataRequest.MaxReasonLength);
        builder.Property(r => r.GuardianAgreement).HasMaxLength(DataRequest.MaxReasonLength);
        builder.Property(r => r.Problem).HasMaxLength(1000);
        builder.Property(r => r.FileKey).HasMaxLength(300);
        builder.Property(r => r.FarewellEmail).HasMaxLength(254);
        builder.Ignore(r => r.FilesToDelete);
        builder.Property<List<string>>("_filesToDelete").AsJson("files_to_delete", []);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<User>().WithMany().HasForeignKey(r => r.RequestedBy).OnDelete(DeleteBehavior.Restrict);
        // One of each kind at a time, even if two requests arrive together.
        builder.HasIndex(r => new { r.UserId, r.Kind }).IsUnique().HasFilter("status IN ('Requested', 'Queued', 'Running')").HasDatabaseName("ix_data_requests_one_open");
        builder.HasIndex(r => new { r.Status, r.RequestedAt });
    }
}

internal sealed class EfDataRequestRepository(PhronesisDbContext db) : IDataRequestRepository
{
    private static readonly DataRequestStatus[] Open = [DataRequestStatus.Requested, DataRequestStatus.Queued, DataRequestStatus.Running];

    public void Add(DataRequest request) => db.Add(request);

    public Task<DataRequest?> FindAsync(Guid id, CancellationToken cancellationToken) => db.Set<DataRequest>().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

    public async Task<IReadOnlyList<DataRequest>> ForAsync(Guid userId, int limit, CancellationToken cancellationToken) =>
        await db.Set<DataRequest>().AsNoTracking().Where(r => r.UserId == userId || r.RequestedBy == userId)
            .OrderByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id).Take(limit).ToListAsync(cancellationToken);

    public Task<bool> HasOpenAsync(Guid userId, DataRequestKind kind, CancellationToken cancellationToken) =>
        db.Set<DataRequest>().AnyAsync(r => r.UserId == userId && r.Kind == kind && Open.Contains(r.Status), cancellationToken);

    public async Task<PagedResult<DataRequest>> ListAsync(DataRequestKind? kind, DataRequestStatus? status, PageRequest page, CancellationToken cancellationToken)
    {
        var query = db.Set<DataRequest>().AsNoTracking().Where(r => (kind == null || r.Kind == kind) && (status == null || r.Status == status));
        var total = await query.LongCountAsync(cancellationToken);
        var items = await query
            .OrderBy(r => r.Status == DataRequestStatus.Requested ? 0 : 1)
            .ThenBy(r => r.Status == DataRequestStatus.Requested ? r.RequestedAt : (DateTimeOffset?)null)
            .ThenByDescending(r => r.RequestedAt).ThenByDescending(r => r.Id)
            .Skip((page.Page - 1) * page.Size).Take(page.Size).ToListAsync(cancellationToken);
        return new PagedResult<DataRequest>(items, page.Page, page.Size, total);
    }

    public Task<DataRequest?> NextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stalled = now - DataRequest.StalledAfter;
        return db.Set<DataRequest>()
            .Where(r => r.Status == DataRequestStatus.Queued || (r.Status == DataRequestStatus.Running && r.StartedAt <= stalled))
            .OrderBy(r => r.RequestedAt).ThenBy(r => r.Id).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DataRequest>> PastKeepingAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<DataRequest>().Where(r => r.Kind == DataRequestKind.Copy && r.Status == DataRequestStatus.Completed && r.ExpiresAt <= now).ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, EmailAddress>> PeopleAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) =>
        await db.Set<User>().AsNoTracking().Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new EmailAddress(u.Email, u.DisplayName), cancellationToken);

    public async Task<IReadOnlyList<Guid>> DecidersAsync(CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>(
            $"""
            SELECT DISTINCT u.id AS "Value" FROM identity.users u JOIN access.user_roles ur ON ur.user_id = u.id JOIN access.role_permissions rp ON rp.role_id = ur.role_id
            WHERE u.status = 'Active' AND rp.permission_code = {Permissions.Privacy.Requests}
            """).ToListAsync(cancellationToken);
}

/// <summary>Follows <see cref="PersonalData"/>.</summary>
internal sealed class AccountEraser(PhronesisDbContext db) : IAccountEraser
{
    public async Task<AccountDeletionCheck> CheckAsync(Guid userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var found = (await db.Database.SqlQueryRaw<string>(PersonalData.Check, userId, now.ToUniversalTime()).ToListAsync(cancellationToken)).Select(PersonalData.Explain).ToList();
        return new AccountDeletionCheck(found.Where(f => f.Blocks).Select(f => f.Text).ToList(), found.Where(f => !f.Blocks).Select(f => f.Text).ToList());
    }

    public async Task<IReadOnlyList<string>> EraseAsync(Guid userId, string email, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var files = await db.Database.SqlQueryRaw<string>(PersonalData.Files, userId).ToListAsync(cancellationToken);
#pragma warning disable CA1308 // Addresses are stored in lower case.
        object[] values = [userId, now.ToUniversalTime(), email.ToLowerInvariant()];
#pragma warning restore CA1308
        foreach (var sql in PersonalData.Records.SelectMany(r => r.Erase))
        {
            await db.Database.ExecuteSqlRawAsync(sql, values, cancellationToken);
        }

        return files;
    }
}

/// <summary>Carries out one waiting request: makes a copy, or deletes an account, then its files, then says so to its former address.</summary>
internal sealed partial class DataRequestRunner(IServiceScopeFactory scopes, ILogger<DataRequestRunner> logger)
{
    /// <summary>After this many tries at the last email the deletion is completed without it: the address may no longer exist.</summary>
    private const int MaxFarewells = 5;

    public static readonly UploadPolicy Policy = new("data-copies", 1024L * 1024 * 1024, [new FileKind("application/zip", [".zip"], [new MagicBytes(0, [0x50, 0x4B, 0x03, 0x04])])]);

    /// <summary>Returns false when nothing was waiting.</summary>
    public async Task<bool> RunNextAsync(CancellationToken cancellationToken)
    {
        var taken = await SendAsync<TakeUpDataRequest, DataRequestWork>(new TakeUpDataRequest(), cancellationToken);
        if (taken is not { IsSuccess: true, Value: { Id: { } id } work })
        {
            return false;
        }

        try
        {
            if (work.Kind == DataRequestKind.Copy)
            {
                await MakeCopyAsync(id, work.UserId, cancellationToken);
            }
            else if (work.Erased || await SendAsync<EraseAccount, bool>(new EraseAccount(id), cancellationToken) is { IsSuccess: true, Value: true })
            {
                await FinishDeletionAsync(id, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(id, ex);
            await SendAsync<DataRequestRunFailed, bool>(new DataRequestRunFailed(id), cancellationToken);
        }

        return true;
    }

    public async Task<int> ClearOldAsync(CancellationToken cancellationToken)
    {
        var cleared = await SendAsync<ClearOldDataCopies, int>(new ClearOldDataCopies(), cancellationToken);
        return cleared.IsSuccess ? cleared.Value : 0;
    }

    private async Task MakeCopyAsync(Guid id, Guid userId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        await using var temporary = new FileStream(
            Path.Combine(Path.GetTempPath(), $"phronesis-data-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await scope.ServiceProvider.GetRequiredService<PersonalDataCopy>()
            .WriteAsync(userId, scope.ServiceProvider.GetRequiredService<IClock>().UtcNow, temporary, cancellationToken);
        temporary.Position = 0;
        var saved = await storage.SaveAsync(temporary, "my-data.zip", Policy, cancellationToken);
        if (saved.IsFailure)
        {
            throw new InvalidOperationException($"The copy couldn't be stored: {saved.Error.Code}.");
        }

        var finished = await SendAsync<FinishMyData, bool>(new FinishMyData(id, saved.Value), cancellationToken);
        if (finished.IsFailure)
        {
            // The account was deleted meanwhile.
            await storage.DeleteAsync(saved.Value.Key, cancellationToken);
        }
    }

    private async Task FinishDeletionAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var erased = await scope.ServiceProvider.GetRequiredService<IQueryHandler<GetErasedAccount, ErasedAccount>>().Handle(new GetErasedAccount(id), cancellationToken);
        if (erased.IsFailure)
        {
            return;
        }

        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        foreach (var key in erased.Value.Files)
        {
            await storage.DeleteAsync(key, cancellationToken);
        }

        if (erased.Value.Email is { } address)
        {
            var words = await scope.ServiceProvider.GetRequiredService<IPlatformConfiguration>().WordingsAsync(cancellationToken);
            var text = words.Of(NoticeTemplates.DeletionDone);
            try
            {
                await scope.ServiceProvider.GetRequiredService<ISupportEmails>()
                    .SendAsync(new EmailAddress(address), text.Title, text.Email, null, "Visit Phronesis", "/", cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && erased.Value.Attempts >= MaxFarewells)
            {
                LogNotTold(id, ex);
            }
        }

        await SendAsync<CompleteDeletion, bool>(new CompleteDeletion(id), cancellationToken);
    }

    private async Task<Domain.Common.Result<TResponse>> SendAsync<TCommand, TResponse>(TCommand command, CancellationToken cancellationToken)
        where TCommand : ICommand<TResponse>
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResponse>>().Handle(command, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Carrying out data request {Id} failed")]
    private partial void LogFailed(Guid id, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Data request {Id} is done, but the person couldn't be emailed")]
    private partial void LogNotTold(Guid id, Exception exception);
}

/// <summary>Carries out waiting requests one at a time, and deletes the files of old copies.</summary>
internal sealed partial class DataRequestSchedule(DataRequestRunner runner, ILogger<DataRequestSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await runner.ClearOldAsync(stoppingToken);
                    await runner.RunNextAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping. A run cut short is taken up again later.
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Data requests failed; trying again shortly")]
    private partial void LogFailed(Exception exception);
}
