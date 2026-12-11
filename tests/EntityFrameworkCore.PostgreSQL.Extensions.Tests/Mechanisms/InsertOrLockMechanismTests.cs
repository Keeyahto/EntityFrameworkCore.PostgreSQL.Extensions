using System.Data.Common;
using EntityFrameworkCore.PostgreSQL.Extensions.Tests.Infrastructure;
using EntityFrameworkCore.PostgreSQL.Extensions.Tests.Query;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Xunit;

namespace EntityFrameworkCore.PostgreSQL.Extensions.Tests.Mechanisms;

[Collection(PostgreSqlCollection.Name)]
[Trait("Category", "PostgreSQL")]
[Trait("MechanismTestCategory", "PostgreSQL")]
public sealed class InsertOrLockMechanismTests(PostgreSqlFixture fixture)
{
    [Fact]
    public async Task ReturnsInsertedAndConflictingRowsWithRequestedTrackingMode()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        var observer = new SqlCommandObserver();
        await using var context = CreateContext(observer);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var inserted = await context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 41, UniqueValue = "selected", Payload = null! },
            row => row.Id,
            tracking: false);

        Assert.Equal(41, inserted.Id);
        Assert.Equal("database-default", inserted.Payload);
        Assert.Empty(context.ChangeTracker.Entries());

        var candidate = new InsertOrLockRow { Id = 41, UniqueValue = "selected", Payload = "candidate" };
        var existing = await context.InsertOrLockAsync(candidate, row => row.Id, tracking: true);
        Assert.Equal("database-default", existing.Payload);
        Assert.Same(existing, context.ChangeTracker.Entries<InsertOrLockRow>().Single().Entity);
        Assert.Equal(EntityState.Unchanged, context.Entry(existing).State);
        Assert.Equal(EntityState.Detached, context.Entry(candidate).State);
        Assert.Equal(2, observer.Count);
        Assert.All(observer.Commands, sql =>
        {
            Assert.Contains("ON CONFLICT ON CONSTRAINT \"PK_InsertOrLockRows\" DO SELECT FOR UPDATE", sql, StringComparison.Ordinal);
            Assert.Contains("\"Payload{Text}\"", sql, StringComparison.Ordinal);
        });
        Assert.All(observer.Commands, sql => Assert.StartsWith("INSERT", sql, StringComparison.OrdinalIgnoreCase));

        existing.Payload = "allocator-update";
        await context.SaveChangesAsync();
        await transaction.CommitAsync();

        await using var verification = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        var saved = await verification.InsertOrLockRows.AsNoTracking().SingleAsync();
        Assert.Equal("allocator-update", saved.Payload);
    }

    [Fact]
    public async Task SupportsCompositePrimaryKeyAndReturnsOnlyOneNativeCommand()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        var observer = new SqlCommandObserver();
        await using var context = CreateContext(observer);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var row = await context.InsertOrLockAsync(
            new CompositeInsertOrLockRow { Left = "left", Right = 7, Payload = "value" },
            value => new { value.Left, value.Right },
            tracking: false);

        Assert.Equal(("left", 7, "value"), (row.Left, row.Right, row.Payload));
        Assert.Single(observer.Commands);
        Assert.Contains("ON CONFLICT ON CONSTRAINT \"PK_CompositeInsertOrLockRows\" DO SELECT FOR UPDATE", observer.Commands[0], StringComparison.Ordinal);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task ParticipatesInBorrowedTransactionAndRollbackRemovesInsertedRow()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        await using var context = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        await using var observer = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 52, UniqueValue = "rollback", Payload = "value" },
            row => row.Id,
            tracking: false);
        Assert.Equal(52, result.Id);
        Assert.Same(transaction, context.Database.CurrentTransaction);
        Assert.Equal(System.Data.ConnectionState.Open, context.Database.GetDbConnection().State);

        await transaction.RollbackAsync();
        Assert.False(await observer.InsertOrLockRows.AsNoTracking().AnyAsync(row => row.Id == 52));
    }

    [Fact]
    public async Task ConcurrentConflictWaitsForTransactionThatInsertedTheRow()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        var observer = new SqlCommandObserver();
        await using var first = CreateContext();
        await using var second = CreateContext(observer);
        await using var monitor = new NpgsqlConnection(fixture.ConnectionString);
        await monitor.OpenAsync();
        await using var firstTransaction = await first.Database.BeginTransactionAsync();
        await using var secondTransaction = await second.Database.BeginTransactionAsync();
        var firstPid = await BackendPidAsync(first);
        var secondPid = await BackendPidAsync(second);

        _ = await first.InsertOrLockAsync(
            new InsertOrLockRow { Id = 63, UniqueValue = "concurrent", Payload = "first" },
            row => row.Id,
            tracking: false);
        var waiting = second.InsertOrLockAsync(
            new InsertOrLockRow { Id = 63, UniqueValue = "concurrent", Payload = "second" },
            row => row.Id,
            tracking: false);

        var wait = await WaitForBlockedInsertOrLockAsync(monitor, secondPid, firstPid, TimeSpan.FromSeconds(10));
        Assert.False(waiting.IsCompleted, $"The conflicting call completed while PostgreSQL reported {wait}.");
        Assert.Equal("Lock", wait.WaitEventType);
        Assert.Contains(firstPid, wait.BlockingPids);
        Assert.Contains("ON CONFLICT ON CONSTRAINT \"PK_InsertOrLockRows\" DO SELECT FOR UPDATE", wait.Query, StringComparison.Ordinal);

        await firstTransaction.CommitAsync();
        var result = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("first", result.Payload);
        await secondTransaction.CommitAsync();
    }

    [Fact]
    public async Task LocksAnAlreadyCommittedConflictRowAgainstConcurrentUpdate()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        await using (var seed = MechanismDmlDatabase.CreateContext(fixture.ConnectionString))
        {
            seed.InsertOrLockRows.Add(new InsertOrLockRow { Id = 65, UniqueValue = "committed-conflict", Payload = "stored" });
            await seed.SaveChangesAsync();
        }

        var observer = new SqlCommandObserver();
        await using var first = CreateContext(observer);
        await using var second = CreateContext();
        await using var monitor = new NpgsqlConnection(fixture.ConnectionString);
        await monitor.OpenAsync();
        await using var firstTransaction = await first.Database.BeginTransactionAsync();
        await using var secondTransaction = await second.Database.BeginTransactionAsync();
        var firstPid = await BackendPidAsync(first);
        var secondPid = await BackendPidAsync(second);
        var firstConnection = first.Database.GetDbConnection();

        var result = await first.InsertOrLockAsync(
            new InsertOrLockRow { Id = 65, UniqueValue = "candidate-value", Payload = "candidate" },
            row => row.Id,
            tracking: false);
        Assert.Equal("stored", result.Payload);
        Assert.Same(firstTransaction, first.Database.CurrentTransaction);
        Assert.Same(firstConnection, first.Database.GetDbConnection());
        Assert.Single(observer.Commands);

        var update = second.Database.ExecuteSqlRawAsync(
            "UPDATE mechanisms.\"InsertOrLock{{Rows}}\" SET \"Payload{{Text}}\" = 'updated' WHERE \"Id\" = 65");
        var wait = await WaitForBlockedUpdateAsync(monitor, secondPid, firstPid, TimeSpan.FromSeconds(10));
        Assert.False(update.IsCompleted, $"The concurrent UPDATE completed while PostgreSQL reported {wait}.");
        Assert.Equal("Lock", wait.WaitEventType);
        Assert.Contains(firstPid, wait.BlockingPids);

        await firstTransaction.CommitAsync();
        Assert.Equal(1, await update.WaitAsync(TimeSpan.FromSeconds(10)));
        await secondTransaction.CommitAsync();
        await using var verification = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        Assert.Equal("updated", await verification.InsertOrLockRows.AsNoTracking().Select(row => row.Payload).SingleAsync());
    }

    [Fact]
    public async Task CancellationWhileWaitingPreservesTheBorrowedTransactionUntilCallerRollsItBack()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        await using var first = CreateContext();
        await using var second = CreateContext();
        await using var monitor = new NpgsqlConnection(fixture.ConnectionString);
        await monitor.OpenAsync();
        await using var firstTransaction = await first.Database.BeginTransactionAsync();
        await using var secondTransaction = await second.Database.BeginTransactionAsync();
        var firstPid = await BackendPidAsync(first);
        var secondPid = await BackendPidAsync(second);
        var secondConnection = second.Database.GetDbConnection();

        _ = await first.InsertOrLockAsync(
            new InsertOrLockRow { Id = 64, UniqueValue = "cancel-wait", Payload = "first" },
            row => row.Id,
            tracking: false);

        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var waiting = second.InsertOrLockAsync(
            new InsertOrLockRow { Id = 64, UniqueValue = "cancel-wait", Payload = "second" },
            row => row.Id,
            tracking: false,
            cancellation.Token);
        _ = await WaitForBlockedInsertOrLockAsync(monitor, secondPid, firstPid, TimeSpan.FromSeconds(10));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Same(secondTransaction, second.Database.CurrentTransaction);
        Assert.Same(secondConnection, second.Database.GetDbConnection());
        Assert.Same(secondConnection, secondTransaction.GetDbTransaction().Connection);
        await secondTransaction.RollbackAsync();
        await firstTransaction.RollbackAsync();
    }

    [Fact]
    public async Task RejectsWrongServerAndUnsupportedTargetsBeforeIssuingSql()
    {
        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        var observer = new SqlCommandObserver();
        await using var context = CreateContext(observer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 73, UniqueValue = "no-transaction", Payload = "value" },
            row => row.Id,
            tracking: false));
        Assert.Equal(0, observer.Count);

        await using var transaction = await context.Database.BeginTransactionAsync();

        if (fixture.ExpectedServerVersion.Major < 19)
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => context.InsertOrLockAsync(
                new InsertOrLockRow { Id = 74, UniqueValue = "wrong-server", Payload = "value" },
                row => row.Id,
                tracking: false));
            Assert.Equal(0, observer.Count);
            return;
        }

        await Assert.ThrowsAsync<NotSupportedException>(() => context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 74, UniqueValue = "wrong-target", Payload = "value" },
            row => row.UniqueValue,
            tracking: false));
        Assert.Equal(0, observer.Count);
    }

    [Fact]
    public async Task ZeroRowsFromSuppressingTriggerFailsExplicitly()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        await using (var setup = MechanismDmlDatabase.CreateContext(fixture.ConnectionString))
        {
            await setup.Database.ExecuteSqlRawAsync("""
                CREATE OR REPLACE FUNCTION mechanisms.suppress_insert_or_lock()
                RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF NEW."UniqueValue" = 'suppress-row' THEN
                        RETURN NULL;
                    END IF;
                    RETURN NEW;
                END;
                $$;
                CREATE TRIGGER suppress_insert_or_lock
                BEFORE INSERT ON mechanisms."InsertOrLock{{Rows}}"
                FOR EACH ROW EXECUTE FUNCTION mechanisms.suppress_insert_or_lock();
                """);
        }

        var observer = new SqlCommandObserver();
        await using var context = CreateContext(observer);
        await using var transaction = await context.Database.BeginTransactionAsync();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 97, UniqueValue = "suppress-row", Payload = "value" },
            row => row.Id,
            tracking: false));
        Assert.Contains("returned none", exception.Message, StringComparison.Ordinal);
        Assert.Single(observer.Commands);

        await transaction.RollbackAsync();
        await using var cleanup = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        await cleanup.Database.ExecuteSqlRawAsync("""
            DROP TRIGGER suppress_insert_or_lock ON mechanisms."InsertOrLock{{Rows}}";
            DROP FUNCTION mechanisms.suppress_insert_or_lock();
            """);
    }

    [Fact]
    public async Task UnrelatedUniqueViolationPropagatesAsNativePostgreSqlError()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        await using var context = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        await using var transaction = await context.Database.BeginTransactionAsync();
        _ = await context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 85, UniqueValue = "unrelated", Payload = "first" },
            row => row.Id,
            tracking: false);
        var exception = await Assert.ThrowsAsync<PostgresException>(() => context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 86, UniqueValue = "unrelated", Payload = "second" },
            row => row.Id,
            tracking: false));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task NamedPrimaryKeyArbiterDoesNotAdmitSameColumnCaseInsensitiveUniqueIndex()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.EnsureSchemaScriptAppliedAsync(fixture.ConnectionString);
        await using (var setup = new NpgsqlConnection(fixture.ConnectionString))
        {
            await setup.OpenAsync();
            await ExecuteAdminSqlAsync(setup, """
                DROP TABLE IF EXISTS mechanisms."CaseInsensitivePrimaryKeys";
                DROP COLLATION IF EXISTS mechanisms.case_insensitive;
                CREATE COLLATION mechanisms.case_insensitive
                    (provider = icu, locale = 'und-u-ks-level2', deterministic = false);
                CREATE TABLE mechanisms."CaseInsensitivePrimaryKeys" (
                    "Key" text NOT NULL CONSTRAINT "PK_CaseInsensitivePrimaryKeys" PRIMARY KEY,
                    "Payload" text NOT NULL);
                CREATE UNIQUE INDEX "UX_CaseInsensitivePrimaryKeys_Key_CI"
                    ON mechanisms."CaseInsensitivePrimaryKeys" ("Key" COLLATE mechanisms.case_insensitive);
                """);
        }

        await using var context = CreateNamedPrimaryKeyContext();
        await using var transaction = await context.Database.BeginTransactionAsync();
        _ = await context.InsertOrLockAsync(
            new CaseInsensitivePrimaryKeyRow { Key = "Key", Payload = "stored" },
            row => row.Key,
            tracking: false);
        await transaction.CommitAsync();

        await using var competingContext = CreateNamedPrimaryKeyContext();
        await using var competingTransaction = await competingContext.Database.BeginTransactionAsync();
        var exception = await Assert.ThrowsAsync<PostgresException>(() => competingContext.InsertOrLockAsync(
            new CaseInsensitivePrimaryKeyRow { Key = "key", Payload = "competing" },
            row => row.Key,
            tracking: false));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, exception.SqlState);
        await competingTransaction.RollbackAsync();
    }

    [Fact]
    public async Task RequiresUpdatePrivilegeForForUpdateConflictAction()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        var role = $"pgext_insert_or_lock_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await ExecuteAdminSqlAsync(admin, $"CREATE ROLE \"{role}\"");
            await ExecuteAdminSqlAsync(admin, $"GRANT USAGE ON SCHEMA mechanisms TO \"{role}\"");
            await ExecuteAdminSqlAsync(admin, $"GRANT INSERT, SELECT ON TABLE mechanisms.\"InsertOrLock{{Rows}}\" TO \"{role}\"");
        }

        try
        {
            await using var context = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
            await using var transaction = await context.Database.BeginTransactionAsync();
            await using (var roleCommand = context.Database.GetDbConnection().CreateCommand())
            {
                roleCommand.Transaction = transaction.GetDbTransaction();
                roleCommand.CommandText = $"SET LOCAL ROLE \"{role}\"";
                await roleCommand.ExecuteNonQueryAsync();
            }
            var exception = await Assert.ThrowsAsync<PostgresException>(() => context.InsertOrLockAsync(
                new InsertOrLockRow { Id = 66, UniqueValue = "missing-update", Payload = "value" },
                row => row.Id,
                tracking: false));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
            await transaction.RollbackAsync();
        }
        finally
        {
            await using var admin = new NpgsqlConnection(fixture.ConnectionString);
            await admin.OpenAsync();
            await ExecuteAdminSqlAsync(admin, $"DROP OWNED BY \"{role}\"");
            await ExecuteAdminSqlAsync(admin, $"DROP ROLE \"{role}\"");
        }
    }

    [Fact]
    public async Task TrackingModeRejectsAnExistingTrackedTargetEntityBeforeIssuingSql()
    {
        if (fixture.ExpectedServerVersion.Major < 19)
        {
            return;
        }

        await MechanismDmlDatabase.ResetAsync(fixture.ConnectionString);
        await using var seed = MechanismDmlDatabase.CreateContext(fixture.ConnectionString);
        seed.InsertOrLockRows.Add(new InsertOrLockRow { Id = 96, UniqueValue = "tracked", Payload = "seed" });
        await seed.SaveChangesAsync();

        var observer = new SqlCommandObserver();
        await using var context = CreateContext(observer);
        _ = await context.InsertOrLockRows.SingleAsync();
        observer.Clear();
        await using var transaction = await context.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 96, UniqueValue = "tracked", Payload = "candidate" },
            row => row.Id,
            tracking: true));
        Assert.Equal(0, observer.Count);
    }

    [Fact]
    public async Task GlobalQueryFilterIsRejectedBeforeIssuingSql()
    {
        var observer = new SqlCommandObserver();
        var options = new DbContextOptionsBuilder<FilteredInsertOrLockContext>()
            .UseProviderTestWarnings()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(observer)
            .Options;
        await using var context = new FilteredInsertOrLockContext(options);
        await using var transaction = await context.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<NotSupportedException>(() => context.InsertOrLockAsync(
            new InsertOrLockRow { Id = 107, UniqueValue = "filtered", Payload = "value" },
            row => row.Id,
            tracking: false));
        Assert.Equal(0, observer.Count);
    }

    [Fact]
    public async Task AutoIncludeIsRejectedBeforeIssuingSql()
    {
        var observer = new SqlCommandObserver();
        var options = new DbContextOptionsBuilder<AutoIncludeInsertOrLockContext>()
            .UseProviderTestWarnings()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(observer)
            .Options;
        await using var context = new AutoIncludeInsertOrLockContext(options);
        await using var transaction = await context.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<NotSupportedException>(() => context.InsertOrLockAsync(
            new AutoIncludeRow { Id = 108, Detail = new AutoIncludeDetail { Value = "value" } },
            row => row.Id,
            tracking: false));
        Assert.Equal(0, observer.Count);
    }

    private MechanismDmlContext CreateContext(SqlCommandObserver? observer = null)
    {
        var options = new DbContextOptionsBuilder<MechanismDmlContext>()
            .UseProviderTestWarnings()
            .UseNpgsql(fixture.ConnectionString)
            .AddInterceptors(observer is null ? [] : [observer])
            .Options;
        return new MechanismDmlContext(options);
    }

    private NamedTextPrimaryKeyContext CreateNamedPrimaryKeyContext()
    {
        var options = new DbContextOptionsBuilder<NamedTextPrimaryKeyContext>()
            .UseProviderTestWarnings()
            .UseNpgsql(fixture.ConnectionString)
            .Options;
        return new NamedTextPrimaryKeyContext(options);
    }

    private static async Task<int> BackendPidAsync(MechanismDmlContext context)
    {
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.Transaction = context.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = "SELECT pg_catalog.pg_backend_pid()";
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<InsertWait> WaitForBlockedInsertOrLockAsync(
        NpgsqlConnection connection,
        int waitingBackend,
        int blockerBackend,
        TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!deadline.IsCancellationRequested)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT wait_event_type, query, pg_catalog.pg_blocking_pids(pid) FROM pg_catalog.pg_stat_activity WHERE pid = @pid AND state = 'active'";
            command.Parameters.AddWithValue("pid", waitingBackend);
            await using var reader = await command.ExecuteReaderAsync(deadline.Token);
            if (await reader.ReadAsync(deadline.Token))
            {
                var waitType = reader.IsDBNull(0) ? null : reader.GetString(0);
                var query = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var blockers = reader.GetFieldValue<int[]>(2);
                if (waitType == "Lock" && blockers.Contains(blockerBackend)
                    && query.Contains("ON CONFLICT ON CONSTRAINT \"PK_InsertOrLockRows\" DO SELECT FOR UPDATE", StringComparison.Ordinal))
                {
                    return new InsertWait(waitType, query, blockers);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), deadline.Token);
        }

        throw new TimeoutException("PostgreSQL did not report the expected InsertOrLockAsync blocker.");
    }

    private static async Task<InsertWait> WaitForBlockedUpdateAsync(
        NpgsqlConnection connection,
        int waitingBackend,
        int blockerBackend,
        TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!deadline.IsCancellationRequested)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT wait_event_type, query, pg_catalog.pg_blocking_pids(pid) FROM pg_catalog.pg_stat_activity WHERE pid = @pid AND state = 'active'";
            command.Parameters.AddWithValue("pid", waitingBackend);
            await using var reader = await command.ExecuteReaderAsync(deadline.Token);
            if (await reader.ReadAsync(deadline.Token))
            {
                var waitType = reader.IsDBNull(0) ? null : reader.GetString(0);
                var query = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                var blockers = reader.GetFieldValue<int[]>(2);
                if (waitType == "Lock" && blockers.Contains(blockerBackend)
                    && query.StartsWith("UPDATE mechanisms.\"InsertOrLock{Rows}\"", StringComparison.Ordinal))
                {
                    return new InsertWait(waitType, query, blockers);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), deadline.Token);
        }

        throw new TimeoutException("PostgreSQL did not report the expected concurrent UPDATE blocker.");
    }

    private static async Task ExecuteAdminSqlAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record InsertWait(string? WaitEventType, string Query, int[] BlockingPids);
}

internal sealed class FilteredInsertOrLockContext(DbContextOptions<FilteredInsertOrLockContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InsertOrLockRow>(entity =>
        {
            entity.ToTable("InsertOrLock{Rows}", "mechanisms");
            entity.HasKey(row => row.Id);
            entity.HasQueryFilter(row => row.Id > 0);
        });
    }
}

internal sealed class AutoIncludeInsertOrLockContext(DbContextOptions<AutoIncludeInsertOrLockContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AutoIncludeRow>(entity =>
        {
            entity.ToTable("AutoIncludeInsertOrLockRows", "mechanisms");
            entity.HasKey(row => row.Id);
            entity.HasOne(row => row.Detail).WithOne().HasForeignKey<AutoIncludeDetail>(detail => detail.Id);
            entity.Navigation(row => row.Detail).AutoInclude();
        });
        modelBuilder.Entity<AutoIncludeDetail>().ToTable("AutoIncludeInsertOrLockDetails", "mechanisms");
    }
}

internal sealed class AutoIncludeRow
{
    public int Id { get; set; }
    public AutoIncludeDetail Detail { get; set; } = new();
}

internal sealed class AutoIncludeDetail
{
    public int Id { get; set; }
    public string Value { get; set; } = string.Empty;
}

internal sealed class NamedTextPrimaryKeyContext(DbContextOptions<NamedTextPrimaryKeyContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CaseInsensitivePrimaryKeyRow>(entity =>
        {
            entity.ToTable("CaseInsensitivePrimaryKeys", "mechanisms");
            entity.HasKey(row => row.Key).HasName("PK_CaseInsensitivePrimaryKeys");
            entity.Property(row => row.Key).ValueGeneratedNever();
        });
    }
}

internal sealed class CaseInsensitivePrimaryKeyRow
{
    public string Key { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
}
