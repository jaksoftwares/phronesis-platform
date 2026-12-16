using System.Globalization;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Phronesis.Api.Tests.Classes;
using Phronesis.Api.Tests.Identity;
using Phronesis.Api.Tests.Infrastructure;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Domain.Identity;
using Phronesis.Infrastructure.Compliance;
using Phronesis.Infrastructure.Persistence;

namespace Phronesis.Api.Tests.Compliance;

/// <summary>
/// The personal-data map (P10.4) against the real tables. Two people get a row in every table it names, with a word of
/// their own in every free-text column; one is erased. All inside a transaction that is rolled back.
/// </summary>
[Collection(nameof(SharedDatabase))]
public sealed class PersonalDataMapTests(IdentityFactory factory) : IClassFixture<IdentityFactory>, IAsyncLifetime
{
    /// <summary>Records of who last changed a setting: single rows that exist already, and that a deletion leaves alone.</summary>
    private const string Settings = "admin.feature_flags";

    /// <summary>
    /// What is still readable after a deletion. Adding to this list is a decision about someone's privacy: it must match
    /// what the map says in words.
    /// </summary>
    private static readonly string[] Stays =
    [
        // The audit trail is never changed.
        "audit.entries.after", "audit.entries.before", "audit.entries.ip_address", "audit.entries.correlation_id", "audit.entries.action", "audit.entries.target_type", "audit.entries.target_id",

        // Codes and ids, not words.
        "learning.teacher_assignments.subject_code", "learning.assigned_work.subject_code", "booking.bookings.credit_reference", "classes.offerings.topic_ids",
        "classes.offerings.material_ids", "commerce.subscriptions.plan_name", "commerce.entitlements.key", "admin.report_exports.subject", "admin.report_exports.failure_reason",

        // Teaching, safeguarding and accounting records.
        "classes.class_sessions.notes", "classes.incidents.description", "classes.incidents.resolution_note",
        "safeguarding.concerns.description", "safeguarding.concerns.excerpt", "safeguarding.concern_records.text", "safeguarding.restrictions.reason",
        "classes.offerings.description", "classes.offerings.title", "classes.question_answers.body",
        "classes.question_answers.hidden_reason", "classes.teacher_earnings.note", "classes.teacher_payouts.reference", "classes.teacher_payouts.note",
        "commerce.orders.settlement_note", "commerce.refunds.reason", "commerce.refunds.code", "commerce.entitlements.reason", "commerce.entitlements.revoked_reason",
        "commerce.payment_submissions.rejection_reason", "commerce.payment_submissions.proof_content_type",
        "commerce.payment_submissions.code", "commerce.payment_submissions.phone", "commerce.payment_submissions.proof_file_name", "commerce.payment_submissions.proof_key",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await ClassSetup.ReleaseAsync(factory);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Every_table_is_in_the_map()
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        var tables = db.Model.GetRelationalModel().Tables.Select(t => $"{t.Schema}.{t.Name}").Distinct().ToList();
        var mapped = PersonalData.Records.SelectMany(r => r.Tables).Concat(PersonalData.NotPersonal).ToList();
        mapped.ShouldBeUnique();
        tables.Except(mapped).ShouldBeEmpty("new tables: say in PersonalData.cs what they hold about people and what a deletion does");
        mapped.Except(tables).ShouldBeEmpty("tables that no longer exist");
    }

    [Fact]
    public async Task A_deletion_leaves_only_what_the_map_says_and_touches_nobody_else_and_a_copy_has_every_subject()
    {
        var (_, gone) = await factory.SignInAsAsync(Roles.Learner);
        var (_, other) = await factory.SignInAsAsync(Roles.Learner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PhronesisDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(Ct);
        await RunAsync(db, "SET LOCAL session_replication_role = replica"); // Rows needn't point at real parents.
        await FillAsync(db, gone, "ZQGONE");
        await FillAsync(db, other, "ZQOTHER");

        // The copy, while there is something to copy.
        using var output = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<PersonalDataCopy>().WriteAsync(other.Id, factory.Time.GetUtcNow(), output, Ct);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Read))
        {
            PersonalDataCopy.Sections.Select(s => s.Name + ".json").Except(zip.Entries.Select(e => e.FullName)).ShouldBeEmpty("each subject finds its rows");
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                (await reader.ReadToEndAsync(Ct)).ShouldNotContain("ZQGONE", customMessage: entry.FullName);
            }
        }

        var before = await RowsWithAsync(db, "ZQOTHER", other.Id);
        before.Count.ShouldBeGreaterThan(60);

        var person = await db.Set<User>().SingleAsync(u => u.Id == gone.Id, Ct);
        person.Erase(factory.Time.GetUtcNow());
        await db.SaveChangesAsync(Ct);
        var files = await scope.ServiceProvider.GetRequiredService<Phronesis.Application.Compliance.IAccountEraser>().EraseAsync(gone.Id, gone.Email, factory.Time.GetUtcNow(), Ct);

        files.ShouldContain("ZQGONE", "the keys of stored files");
        var written = PersonalData.Records.Single(r => r.Tables.Contains("content.resources")).Tables;
        (await ColumnsWithAsync(db, "ZQGONE")).Where(c => !written.Contains(c[..c.LastIndexOf('.')])).Except(Stays).ShouldBeEmpty();
        (await ColumnsWithAsync(db, gone.Email)).Except(Stays).ShouldBeEmpty("the address is nowhere but the audit trail");
        (await RowsWithAsync(db, "ZQOTHER", other.Id)).ShouldBe(before, "another person's data is untouched");
        await transaction.RollbackAsync(Ct);
    }

    // ---------------------------------------------------------------- rows for everyone

    private static IEnumerable<string> Tables => PersonalData.Records.Where(r => !r.Tables.Contains(Settings)).SelectMany(r => r.Tables).Where(t => t != "identity.users");

    private sealed record Column(string Name, string Type, int? Length, bool Generated);

    private static async Task FillAsync(PhronesisDbContext db, User user, string word)
    {
        var ids = new Dictionary<string, Guid>();
        Guid IdOf(string table) => ids.TryGetValue(table, out var id) ? id : ids[table] = Guid.CreateVersion7();

        // Rows made by signing in and the seeder would clash with unique indexes.
        await RunAsync(db, $"DELETE FROM access.user_roles WHERE user_id = '{user.Id}'");
        await RunAsync(db, $"DELETE FROM identity.password_credentials WHERE user_id = '{user.Id}'");
        await RunAsync(db, $"DELETE FROM identity.authenticators WHERE user_id = '{user.Id}'");
        await RunAsync(db, $"UPDATE identity.users SET status_reason = '{word}' WHERE id = '{user.Id}'");
        foreach (var table in Tables)
        {
            var values = (await ColumnsAsync(db, table)).Where(c => !c.Generated).ToDictionary(c => c.Name, c => Value(table, c, user, word, IdOf));
            await RunAsync(db, $"INSERT INTO {table} ({string.Join(", ", values.Keys.Select(k => $"\"{k}\""))}) VALUES ({string.Join(", ", values.Values)})");
        }
    }

    private static string Value(string table, Column c, User user, string word, Func<string, Guid> idOf)
    {
        string Id(string t) => $"'{idOf(t)}'::uuid";
        var json = $$"""[{"key": "{{word}}", "fileName": "{{word}}", "feedback": "{{word}}"}]""";
        return (table, c.Name) switch
        {
            (_, "id") => Id(table),
            ("access.user_roles", "role_id") => "(SELECT id FROM access.roles WHERE key = 'learner')",
            (_, "learner_id") => Id("people.learners"),
            (_, "application_id") => Id("people.teacher_applications"),
            (_, "ticket_id") => Id("support.tickets"),
            (_, "offering_id") => Id("classes.offerings"),
            (_, "order_id") => Id("commerce.orders"),
            (_, "resource_id" or "paper_id") => Id("content.resources"),
            (_, "authenticator_id") => Id("identity.authenticators"),
            ("identity.session_retired_tokens", "session_id") => Id("identity.sessions"),
            ("learning.assigned_work", "learner_ids") => $"ARRAY[{Id("people.learners")}]",
            ("assessment.attempts", "results") => $$"""'[{"questionId": "{{Guid.NewGuid()}}", "score": 1, "marks": 2, "feedback": "{{word}}"}]'""",
            ("assessment.attempts", "layout") => "'[]'",
            ("outbox.messages", "payload") => $$"""'{"userId": "{{user.Id}}", "note": "{{word}}"}'""",
            ("store.preview_opens", "viewer") => $"'user:{user.Id}'",
            (_, "status") => $"'{Status(table)}'",
            ("compliance.data_requests", "kind") => "'Copy'",
            ("classes.incidents", "kind") => "'TeacherNoShow'",
            (_, "concern_id") => Id("safeguarding.concerns"),
            (_, "raised_by" or "mode" or "format") when c.Type != "uuid" => "'x'",
            ("support.ticket_messages", "is_internal") => "false",
            (_, "email" or "invited_email" or "normalized_email") when c.Length > 100 => $"'{user.Email}'",
            (_, "number" or "invoice_number" or "version") when c.Type is "integer" or "bigint" => "(900000 + random() * 1000000000)::int",
            _ => c.Type switch
            {
                "uuid" => $"'{user.Id}'::uuid",
                "ARRAY" => "'{}'",
                "jsonb" => table is "commerce.orders" or "commerce.entitlements" or "booking.bookings" ? "'[]'" : $"'{json}'",
                "boolean" => "false",
                "date" => "DATE '2013-05-04'",
                "timestamp with time zone" => "TIMESTAMPTZ '2026-01-05 10:00Z'",
                "integer" or "bigint" or "numeric" => "1",
                "tsvector" => "NULL",
                // Short columns hold codes, not words, apart from these.
                _ when c.Length is null or > 40 || c.Name is "phone" or "phone_number" or "code" or "tsc_number" => $"'{word}'",
                _ => $"'{user.Id.ToString("N", CultureInfo.InvariantCulture)[^Math.Min(8, c.Length.Value)..]}'",
            },
        };
    }

    private static string Status(string table) => table switch
    {
        "commerce.orders" => "AwaitingPayment",
        "store.marking_scheme_requests" => "UnderReview",
        "people.teacher_applications" => "Approved",
        "assessment.attempts" or "compliance.data_requests" => "Completed",
        "support.tickets" => "New",
        "classes.class_sessions" => "Open",
        _ => "Active",
    };

    private static async Task<List<Column>> ColumnsAsync(PhronesisDbContext db, string table)
    {
        var parts = table.Split('.');
        var found = new List<Column>();
        await using var command = Command(db, $"""
            SELECT column_name, data_type, character_maximum_length, is_generated = 'ALWAYS' OR is_identity = 'YES'
            FROM information_schema.columns WHERE table_schema = '{parts[0]}' AND table_name = '{parts[1]}'
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            found.Add(new Column(reader.GetString(0), reader.GetString(1), await reader.IsDBNullAsync(2, Ct) ? null : reader.GetInt32(2), reader.GetBoolean(3)));
        }

        return found;
    }

    // ---------------------------------------------------------------- what can still be read

    /// <summary>The columns where <paramref name="text"/> can be read, anywhere in the mapped tables.</summary>
    private static async Task<List<string>> ColumnsWithAsync(PhronesisDbContext db, string text)
    {
        var found = new List<string>();
        foreach (var table in Tables.Append("identity.users"))
        {
            foreach (var column in await ColumnsAsync(db, table))
            {
                await using var command = Command(db, $"SELECT count(*) FROM {table} t WHERE position('{text}' in t.\"{column.Name}\"::text) > 0");
                if ((long)(await command.ExecuteScalarAsync(Ct))! > 0)
                {
                    found.Add($"{table}.{column.Name}");
                }
            }
        }

        return found;
    }

    private static async Task<List<string>> RowsWithAsync(PhronesisDbContext db, string word, Guid userId)
    {
        var found = new List<string>();
        foreach (var table in Tables.Append("identity.users"))
        {
            await using var command = Command(db, $"SELECT t::text FROM {table} t WHERE position('{word}' in t::text) > 0 OR position('{userId}' in t::text) > 0 ORDER BY 1");
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                found.Add($"{table}: {reader.GetString(0)}");
            }
        }

        return found;
    }

    private static async Task RunAsync(PhronesisDbContext db, string sql)
    {
        await using var command = Command(db, sql);
        try
        {
            await command.ExecuteNonQueryAsync(Ct);
        }
        catch (PostgresException ex)
        {
            throw new InvalidOperationException($"{ex.MessageText} in: {sql}", ex);
        }
    }

    private static NpgsqlCommand Command(PhronesisDbContext db, string sql)
    {
#pragma warning disable CA2100 // Table and column names from the map and the model, and values made here.
        return new NpgsqlCommand(sql, (NpgsqlConnection)db.Database.GetDbConnection());
#pragma warning restore CA2100
    }
}
