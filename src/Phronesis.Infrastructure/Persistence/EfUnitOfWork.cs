using Microsoft.EntityFrameworkCore;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;

namespace Phronesis.Infrastructure.Persistence;

/// <summary>
/// One database transaction per command. On success the change tracker is saved (timestamps, outbox and
/// audit entries included) and committed; on a failed result or exception everything is rolled back and
/// the tracker cleared so nothing leaks into a later save.
/// </summary>
internal sealed class EfUnitOfWork(PhronesisDbContext db) : IUnitOfWork
{
    private static readonly Error ChangedMeanwhile =
        Error.Conflict("common.changed_meanwhile", "Someone else changed this at the same time. Reload it and try again.");

    public Task FlushAsync(CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Flush only inside a command's transaction; outside it, the save would be final.");
        }

        return db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Result<T>> ExecuteInTransaction<T>(Func<CancellationToken, Task<Result<T>>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);

        if (db.Database.CurrentTransaction is not null)
        {
            // Nested command (a handler sending another command): join the outer transaction.
            return await work(cancellationToken);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var result = await work(cancellationToken);
            if (result.IsFailure)
            {
                await transaction.RollbackAsync(cancellationToken);
                db.ChangeTracker.Clear();
                return result;
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Two people acted on the same thing at once (e.g. two finance admins on one payment): the second is
            // told to reload rather than overwriting the first.
            await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            return Result.Failure<T>(ChangedMeanwhile);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }
}
