using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Phronesis.Application.Abstractions;
using Phronesis.Application.People;
using Phronesis.Application.Reporting;
using Phronesis.Domain.Identity;
using Phronesis.Domain.Reporting;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Infrastructure.Reporting;

/// <summary>Runs <see cref="ReportQueries"/>. The reports read live tables: each statement is bounded by its period and the indexes made for it.</summary>
internal sealed class SqlReportData(PhronesisDbContext db) : IReportData
{
    public Task<IReadOnlyList<ReportFigure>> FiguresAsync(ReportKind kind, ReportScope scope, CancellationToken cancellationToken) =>
        FiguresAsync(ReportQueries.All[kind].Figures, scope, cancellationToken);

    public Task<IReadOnlyList<ReportFigure>> PaperSalesAsync(ReportScope scope, CancellationToken cancellationToken) =>
        FiguresAsync(ReportQueries.PaperSales, scope, cancellationToken);

    public Task<IReadOnlyList<ReportFigure>> ConcernsAsync(ReportScope scope, CancellationToken cancellationToken) =>
        FiguresAsync(ReportQueries.Concerns, scope, cancellationToken);

    public Task<ReportTable> PeriodsAsync(ReportKind kind, ReportScope scope, ReportGrouping groupBy, CancellationToken cancellationToken) =>
        TableAsync(ReportQueries.All[kind].Periods, scope, groupBy, cancellationToken);

    public async Task<IReadOnlyList<ReportTable>> BreakdownsAsync(ReportKind kind, ReportScope scope, CancellationToken cancellationToken)
    {
        var tables = new List<ReportTable>();
        foreach (var query in ReportQueries.All[kind].Breakdowns)
        {
            tables.Add(await TableAsync(query, scope, ReportGrouping.Month, cancellationToken));
        }

        return tables;
    }

    public IReadOnlyList<string> Headers(ReportKind kind) => ReportQueries.All[kind].Rows.Columns.Select(c => c.Header).ToList();

    public async IAsyncEnumerable<IReadOnlyList<string?>> RowsAsync(
        ReportKind kind, ReportScope scope, int? limit, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (sql, columns) = ReportQueries.All[kind].Rows;
        await foreach (var reader in ReadAsync(sql, scope, ReportGrouping.Month, limit, cancellationToken))
        {
            var row = new string?[columns.Count];
            for (var i = 0; i < columns.Count; i++)
            {
                var text = reader.IsDBNull(i) ? null : reader.GetString(i);
                row[i] = columns[i].IsCounty && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var code) ? Counties.Find(code)?.Name ?? text : text;
            }

            yield return row;
        }
    }

    private async Task<IReadOnlyList<ReportFigure>> FiguresAsync(FiguresQuery query, ReportScope scope, CancellationToken cancellationToken)
    {
        IReadOnlyList<ReportFigure> figures = [];
        await foreach (var reader in ReadAsync(query.Sql, scope, ReportGrouping.Month, null, cancellationToken))
        {
            figures = query.Figures.Select((f, i) => new ReportFigure(f.Key, f.Name, f.Unit, f.Now, f.Note, Number(reader, i, f.Unit))).ToList();
        }

        return figures;
    }

    private async Task<ReportTable> TableAsync(TableQuery query, ReportScope scope, ReportGrouping groupBy, CancellationToken cancellationToken)
    {
        var rows = new List<ReportRow>();
        await foreach (var reader in ReadAsync(query.Sql, scope, groupBy, null, cancellationToken))
        {
            var key = reader.GetString(0);
            rows.Add(new ReportRow(key, reader.IsDBNull(1) ? key : reader.GetString(1), query.Columns.Select((c, i) => Number(reader, i + 2, c.Unit)).ToList()));
        }

        return new ReportTable(query.Key, query.Name, query.Columns, rows);
    }

    internal static decimal? Number(DbDataReader reader, int column, ReportUnit unit)
    {
        if (reader.IsDBNull(column))
        {
            return null;
        }

        var value = Convert.ToDecimal(reader.GetValue(column), CultureInfo.InvariantCulture);
        return unit switch
        {
            ReportUnit.Money => Math.Round(value, 2, MidpointRounding.AwayFromZero),
            ReportUnit.Count => value,
            _ => Math.Round(value, 1, MidpointRounding.AwayFromZero),
        };
    }

    [SuppressMessage("Security", "CA2100:Review SQL queries for security vulnerabilities", Justification = "Every statement is a constant in ReportQueries or NationalQueries; values are parameters.")]
    internal async IAsyncEnumerable<DbDataReader> ReadAsync(
        string sql, ReportScope scope, ReportGrouping groupBy, int? limit, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = 300;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            Add(command, "from", NpgsqlDbType.TimestampTz, scope.From.ToUniversalTime());
            Add(command, "to", NpgsqlDbType.TimestampTz, scope.To.ToUniversalTime());
            Add(command, "now", NpgsqlDbType.TimestampTz, scope.Now.ToUniversalTime());
            Add(command, "grade", NpgsqlDbType.Integer, scope.Grade);
            Add(command, "subject", NpgsqlDbType.Text, scope.Subject);
            Add(command, "plan", NpgsqlDbType.Text, scope.Plan);
            Add(command, "county", NpgsqlDbType.Integer, scope.CountyCode);
            Add(command, "unit", NpgsqlDbType.Text, groupBy.ToString().ToLowerInvariant());
            Add(command, "limit", NpgsqlDbType.Bigint, (long?)limit);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                yield return reader;
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static void Add(DbCommand command, string name, NpgsqlDbType type, object? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
}

internal sealed class ReportExportConfiguration : IEntityTypeConfiguration<ReportExport>
{
    public void Configure(EntityTypeBuilder<ReportExport> builder)
    {
        builder.ToTable("report_exports", Schemas.Admin);
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Kind).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.Status).HasConversion<string>().HasMaxLength(20);
        builder.Property(e => e.From).HasColumnName("from_date");
        builder.Property(e => e.To).HasColumnName("to_date");
        builder.Property(e => e.Subject).HasMaxLength(60);
        builder.Property(e => e.Plan).HasMaxLength(40);
        builder.Property(e => e.FileKey).HasMaxLength(300);
        builder.Property(e => e.FailureReason).HasMaxLength(ReportExport.MaxFailureLength);
        builder.Ignore(e => e.Scope);
        builder.HasOne<User>().WithMany().HasForeignKey(e => e.RequestedBy).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(e => new { e.RequestedBy, e.RequestedAt });
        builder.HasIndex(e => new { e.Status, e.RequestedAt });
    }
}

internal sealed class EfReportExportRepository(PhronesisDbContext db) : IReportExportRepository
{
    public void Add(ReportExport export) => db.Add(export);

    public Task<ReportExport?> FindAsync(Guid id, CancellationToken cancellationToken) =>
        db.Set<ReportExport>().SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    public async Task<IReadOnlyList<ReportExport>> ForAsync(Guid userId, int limit, CancellationToken cancellationToken) =>
        await db.Set<ReportExport>().AsNoTracking().Where(e => e.RequestedBy == userId)
            .OrderByDescending(e => e.RequestedAt).ThenByDescending(e => e.Id).Take(limit).ToListAsync(cancellationToken);

    public Task<int> WaitingAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<ReportExport>().CountAsync(
            e => e.RequestedBy == userId && (e.Status == ReportExportStatus.Queued || e.Status == ReportExportStatus.Running), cancellationToken);

    public Task<ReportExport?> NextAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stalled = now - ReportExport.StalledAfter;
        return db.Set<ReportExport>()
            .Where(e => e.Status == ReportExportStatus.Queued || (e.Status == ReportExportStatus.Running && e.StartedAt <= stalled))
            .OrderBy(e => e.RequestedAt).ThenBy(e => e.Id).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ReportExport>> PastKeepingAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Set<ReportExport>().Where(e => e.Status == ReportExportStatus.Ready && e.ExpiresAt <= now).ToListAsync(cancellationToken);
}

/// <summary>Writes one waiting export: rows go from the database to a temporary file, then into private storage.</summary>
internal sealed partial class ReportExportWriter(IServiceScopeFactory scopes, ILogger<ReportExportWriter> logger)
{
    /// <summary>The byte-order mark <see cref="Csv"/> starts files with stands in for a signature, as CSV has none.</summary>
    public static readonly UploadPolicy Policy = new("exports", 200 * 1024 * 1024, [new FileKind("text/csv", [".csv"], [new MagicBytes(0, [0xEF, 0xBB, 0xBF])])]);

    /// <summary>Returns false when nothing was waiting.</summary>
    public async Task<bool> WriteNextAsync(CancellationToken cancellationToken)
    {
        var taken = await SendAsync<TakeUpReportExport, ReportExportWork>(new TakeUpReportExport(), cancellationToken);
        if (taken is not { IsSuccess: true, Value: { Id: { } id, Request: { } request } })
        {
            return false;
        }

        StoredFile? file = null;
        var rows = 0;
        string? reason = null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            (file, rows, reason) = await WriteAsync(scope.ServiceProvider, request, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogFailed(id, ex);
        }

        var finished = await SendAsync<FinishReportExport, bool>(new FinishReportExport(id, file, rows, reason), cancellationToken);
        if (finished.IsFailure && file is not null)
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IFileStorage>().DeleteAsync(file.Key, cancellationToken);
        }

        return true;
    }

    private static async Task<(StoredFile? File, int Rows, string? Reason)> WriteAsync(IServiceProvider services, ReportRequest request, CancellationToken cancellationToken)
    {
        var data = services.GetRequiredService<IReportData>();
        var now = services.GetRequiredService<IClock>().UtcNow;
        var rows = 0;
        await using var temporary = new FileStream(
            Path.Combine(Path.GetTempPath(), $"phronesis-export-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await using (var writer = new StreamWriter(temporary, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true))
        {
            await writer.WriteAsync(Csv.Row(data.Headers(request.Kind)).AsMemory(), cancellationToken);
            await foreach (var row in data.RowsAsync(request.Kind, request.At(now), null, cancellationToken))
            {
                await writer.WriteAsync(Csv.Row(row).AsMemory(), cancellationToken);
                rows++;
            }
        }

        temporary.Position = 0;
        var saved = await services.GetRequiredService<IFileStorage>().SaveAsync(temporary, request.FileName, Policy, cancellationToken);
        return saved.IsSuccess ? (saved.Value, rows, null) : (null, 0, "The file would be too large. Choose a shorter period or add a filter.");
    }

    public async Task<int> ClearOldAsync(CancellationToken cancellationToken)
    {
        var cleared = await SendAsync<ClearOldReportExports, int>(new ClearOldReportExports(), cancellationToken);
        return cleared.IsSuccess ? cleared.Value : 0;
    }

    private async Task<Domain.Common.Result<TResponse>> SendAsync<TCommand, TResponse>(TCommand command, CancellationToken cancellationToken)
        where TCommand : ICommand<TResponse>
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICommandHandler<TCommand, TResponse>>().Handle(command, cancellationToken);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Writing report export {Id} failed")]
    private partial void LogFailed(Guid id, Exception exception);
}

/// <summary>Writes waiting exports one at a time, so a large report never takes the server from everyone else, and deletes old files.</summary>
internal sealed partial class ReportExportSchedule(ReportExportWriter writer, ILogger<ReportExportSchedule> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            do
            {
                try
                {
                    await writer.ClearOldAsync(stoppingToken);
                    await writer.WriteNextAsync(stoppingToken);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Report exports failed; trying again shortly")]
    private partial void LogFailed(Exception exception);
}
