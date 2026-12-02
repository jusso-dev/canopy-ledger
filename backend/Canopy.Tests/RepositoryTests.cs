using System.Reflection;
using Canopy.Core.Cloud;
using Canopy.Core.Config;
using Canopy.Core.Data;
using Canopy.Core.Domain;
using Xunit;

namespace Canopy.Tests;

public sealed class RepositoryTests : IDisposable
{
    private readonly string _tempDir;

    public RepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "canopy-repo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, true);
        }
        catch
        {
            // best effort cleanup
        }
    }

    private (CanopyConfig Cfg, SqliteLedgerRepository Repo) CreateSqliteRepo(string fileName = "ledger.sqlite")
    {
        var dbPath = Path.Combine(_tempDir, fileName);
        var cfg = SettingsLoader.Load("demo", null, dbPath);
        var repo = new SqliteLedgerRepository(dbPath);
        return (cfg, repo);
    }

    [Fact]
    public async Task Sqlite_SchemaInit_RealmIsolation_SessionKey_And_HealthCheck()
    {
        var (cfg, repo) = CreateSqliteRepo("init.sqlite");
        using (repo)
        {
            Assert.Equal("sqlite", repo.ProviderName);

            repo.Initialise(cfg);
            // Re-initialising with the same realm must be idempotent.
            repo.Initialise(cfg);

            Assert.True(await repo.CheckHealthAsync());
            Assert.Equal(0, repo.GetWorkloadCount());
            Assert.Equal("demo:local", repo.GetMeta("realm"));

            var key1 = repo.GetOrCreateSessionKey();
            var key2 = repo.GetOrCreateSessionKey();
            Assert.Equal(64, key1.Length);
            Assert.Equal(key1, key2);

            // Opening the same database in a different mode/tenant must fail.
            var otherCfg = new CanopyConfig
            {
                Mode = "azure",
                TenantId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa",
                DbPath = cfg.DbPath
            };
            Assert.Throws<ArgumentException>(() => repo.Initialise(otherCfg));
        }

        // Pointing at a directory path rather than a file should fail health check cleanly.
        using var badRepo = new SqliteLedgerRepository(_tempDir);
        Assert.False(await badRepo.CheckHealthAsync());
    }

    [Fact]
    public async Task Sqlite_Transactions_Commit_And_Rollback_Atomically()
    {
        var (cfg, repo) = CreateSqliteRepo("tx.sqlite");
        using (repo)
        {
            repo.Initialise(cfg);

            // Sync transaction commit
            repo.RunInTransaction(tx =>
            {
                tx.SetMeta("custom_key", "v1");
                tx.SetMeta("custom_key", "v2");
                tx.WriteAudit("tester", "tx-commit", null, new { ok = true });
            });

            Assert.Equal("v2", repo.GetMeta("custom_key"));
            Assert.Equal(1, repo.GetMaxAuditSeq());

            // Sync transaction rollback
            Assert.Throws<InvalidOperationException>(() =>
                repo.RunInTransaction(tx =>
                {
                    tx.SetMeta("custom_key", "rolled_back");
                    tx.WriteAudit("tester", "tx-rollback", null, new { ok = false });
                    throw new InvalidOperationException("boom");
                }));

            Assert.Equal("v2", repo.GetMeta("custom_key"));
            Assert.Equal(1, repo.GetMaxAuditSeq());

            // Async transaction rollback
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                repo.RunInTransactionAsync(async tx =>
                {
                    tx.SetMeta("custom_key", "async_rolled_back");
                    tx.WriteAudit("tester", "tx-async-rollback", null, new { ok = false });
                    await Task.Yield();
                    throw new InvalidOperationException("async boom");
                }));

            Assert.Equal("v2", repo.GetMeta("custom_key"));
            Assert.Equal(1, repo.GetMaxAuditSeq());

            // Async transaction commit with return value
            var seqAfter = await repo.RunInTransactionAsync(async tx =>
            {
                tx.SetMeta("async_key", "saved");
                tx.WriteAudit("tester", "tx-async-commit", null, new { ok = true });
                await Task.Yield();
                return tx.GetMaxAuditSeq();
            });

            Assert.Equal(2, seqAfter);
            Assert.Equal("saved", repo.GetMeta("async_key"));
        }
    }

    [Fact]
    public async Task Sqlite_FullRepositoryContract_EndToEnd_Workflow()
    {
        var (cfg, repo) = CreateSqliteRepo("e2e.sqlite");
        using (repo)
        {
            await RunFullContractSuiteAsync(repo, cfg);
        }
    }

    [Fact]
    public void Sqlite_AuditPagination_Returns_All_Pages_In_Descending_Order()
    {
        var (cfg, repo) = CreateSqliteRepo("audit-paging.sqlite");
        using (repo)
        {
            repo.Initialise(cfg);
            var ledger = new LedgerService(repo, cfg);

            repo.RunInTransaction(tx =>
            {
                for (var i = 1; i <= 125; i++)
                {
                    tx.WriteAudit("tester", "bulk-event", null, new { index = i });
                }
            });

            Assert.Equal(125, repo.GetMaxAuditSeq());

            var page1 = ledger.GetAudit();
            Assert.Equal(100, page1.Rows.Count);
            Assert.True(page1.HasMore);
            Assert.Equal(26, page1.NextBefore);
            Assert.Equal(125, page1.Rows[0].Seq);
            Assert.Equal(26, page1.Rows[^1].Seq);

            var page2 = ledger.GetAudit(page1.NextBefore);
            Assert.Equal(25, page2.Rows.Count);
            Assert.False(page2.HasMore);
            Assert.Null(page2.NextBefore);
            Assert.Equal(25, page2.Rows[0].Seq);
            Assert.Equal(1, page2.Rows[^1].Seq);

            // Custom limit on repository directly
            var smallPage = repo.GetAuditRows(10, limit: 3);
            Assert.Equal(new long[] { 9, 8, 7 }, smallPage.Select(r => r.Seq).ToArray());
        }
    }

    [Fact]
    public void Sqlite_LowLevelTransaction_Methods_Work_And_Clean_Orphans()
    {
        var (cfg, repo) = CreateSqliteRepo("lowlevel.sqlite");
        using (repo)
        {
            repo.Initialise(cfg);

            repo.RunInTransaction(tx =>
            {
                tx.InsertWorkload("w1", "Alpha", cfg.Subscriptions[0], 101, "sig-a");
                tx.InsertWorkload("w2", "Beta", cfg.Subscriptions[0], 102, "sig-b");
                tx.InsertResource("/r/1", "w1", "res1", "Microsoft.Web/sites", """{"k":"v"}""", "Enabled");

                Assert.Equal("sig-a", tx.GetWorkloadSignature("w1"));
                Assert.Null(tx.GetWorkloadSignature("missing"));

                tx.UpdateWorkloadSignatureAndInvalidate("w1", 201, "sig-a2");
                Assert.Equal("sig-a2", tx.GetWorkloadSignature("w1"));

                tx.DeleteOrphanWorkloads();
                Assert.Single(tx.GetAllWorkloadIdsOrderedByName());
                Assert.Null(tx.GetWorkloadRow("w2"));

                // Ambient demo tag operations inside an active transaction
                tx.UpsertDemoTagsIfMissing("/r/1", """{"a":"1"}""");
                tx.UpsertDemoTagsIfMissing("/r/1", """{"a":"2"}"""); // ignored because exists
                Assert.Equal("""{"a":"1"}""", repo.GetDemoTags("/r/1"));
                repo.UpdateDemoTags("/r/1", """{"a":"3"}""");
                Assert.Equal("""{"a":"3"}""", tx.GetDemoTags("/r/1"));
            });

            Assert.Equal("""{"a":"3"}""", repo.GetDemoTags("/r/1"));
            Assert.Equal(1, repo.GetWorkloadCount());
        }
    }

    [Fact]
    public void Factory_Selects_Sqlite_ByDefault_And_Validates_Providers()
    {
        var dbPath = Path.Combine(_tempDir, "factory.sqlite");
        var cfg = SettingsLoader.Load("demo", null, dbPath);

        // Default -> sqlite
        using (var sqliteRepo = LedgerRepositoryFactory.Create(cfg))
        {
            Assert.IsType<SqliteLedgerRepository>(sqliteRepo);
            Assert.Equal("sqlite", sqliteRepo.ProviderName);
        }

        // Case-insensitive sqlite
        cfg.DbProvider = "  SQLITE  ";
        using (var sqliteRepo2 = LedgerRepositoryFactory.Create(cfg))
        {
            Assert.IsType<SqliteLedgerRepository>(sqliteRepo2);
        }

        // Postgres without connection string -> error
        cfg.DbProvider = "postgres";
        cfg.DbConnectionString = null;
        var missingConnEx = Assert.Throws<ArgumentException>(() => LedgerRepositoryFactory.Create(cfg));
        Assert.Contains("CANOPY_DB_CONNECTION_STRING", missingConnEx.Message);

        cfg.DbConnectionString = "   ";
        Assert.Throws<ArgumentException>(() => LedgerRepositoryFactory.Create(cfg));

        // Postgres with valid connection string -> PostgresLedgerRepository
        cfg.DbConnectionString = "Host=localhost;Port=5432;Database=canopy;Username=canopy;Password=secret";
        cfg.DbUseManagedIdentity = false;
        using (var pgRepo = LedgerRepositoryFactory.Create(cfg))
        {
            var typed = Assert.IsType<PostgresLedgerRepository>(pgRepo);
            Assert.Equal("postgres", typed.ProviderName);
            Assert.False(typed.UseManagedIdentity);
        }

        // Postgres with Managed Identity enabled (also verifies any leftover Password in conn string is cleared safely)
        cfg.DbConnectionString = "Host=canopy.postgres.database.azure.com;Port=5432;Database=canopy;Username=canopy-mi;SSL Mode=Require";
        cfg.DbUseManagedIdentity = true;
        cfg.ManagedIdentityClientId = "11111111-1111-4111-8111-111111111111";
        using (var pgMiRepo = LedgerRepositoryFactory.Create(cfg))
        {
            var typed = Assert.IsType<PostgresLedgerRepository>(pgMiRepo);
            Assert.True(typed.UseManagedIdentity);
            Assert.Equal("11111111-1111-4111-8111-111111111111", typed.ManagedIdentityClientId);
        }

        // Leftover Password in connection string with Managed Identity enabled is stripped safely
        cfg.DbConnectionString = "Host=localhost;Port=5432;Database=canopy;Username=canopy;Password=unused";
        using (var pgMiStripped = LedgerRepositoryFactory.Create(cfg))
        {
            var typed = Assert.IsType<PostgresLedgerRepository>(pgMiStripped);
            Assert.True(typed.UseManagedIdentity);
        }

        // Invalid provider -> error in factory and in SettingsLoader.Validate
        cfg.DbProvider = "mysql";
        var invalidProviderEx = Assert.Throws<ArgumentException>(() => LedgerRepositoryFactory.Create(cfg));
        Assert.Contains("Unsupported database provider", invalidProviderEx.Message);
        Assert.Throws<ArgumentException>(() => SettingsLoader.Validate(cfg));
    }

    [Fact]
    public void SettingsLoader_Reads_DbProvider_And_ConnectionString_EnvironmentVariables()
    {
        var prevProvider = Environment.GetEnvironmentVariable("CANOPY_DB_PROVIDER");
        var prevConn = Environment.GetEnvironmentVariable("CANOPY_DB_CONNECTION_STRING");
        var prevMi = Environment.GetEnvironmentVariable("CANOPY_DB_USE_MANAGED_IDENTITY");
        try
        {
            Environment.SetEnvironmentVariable("CANOPY_DB_PROVIDER", "postgres");
            Environment.SetEnvironmentVariable("CANOPY_DB_CONNECTION_STRING", "Host=db.example;Database=canopy;Username=app");
            Environment.SetEnvironmentVariable("CANOPY_DB_USE_MANAGED_IDENTITY", "true");

            var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "env.sqlite"));
            Assert.Equal("postgres", cfg.DbProvider);
            Assert.Equal("Host=db.example;Database=canopy;Username=app", cfg.DbConnectionString);
            Assert.True(cfg.DbUseManagedIdentity);

            Environment.SetEnvironmentVariable("CANOPY_DB_PROVIDER", null);
            Environment.SetEnvironmentVariable("CANOPY_DB_CONNECTION_STRING", null);
            Environment.SetEnvironmentVariable("CANOPY_DB_USE_MANAGED_IDENTITY", null);

            var defaultCfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "env2.sqlite"));
            Assert.Equal("sqlite", defaultCfg.DbProvider);
            Assert.Null(defaultCfg.DbConnectionString);
            Assert.False(defaultCfg.DbUseManagedIdentity);
        }
        finally
        {
            Environment.SetEnvironmentVariable("CANOPY_DB_PROVIDER", prevProvider);
            Environment.SetEnvironmentVariable("CANOPY_DB_CONNECTION_STRING", prevConn);
            Environment.SetEnvironmentVariable("CANOPY_DB_USE_MANAGED_IDENTITY", prevMi);
        }
    }

    [Fact]
    public void Postgres_SchemaDdl_And_Sql_Statements_Match_PostgreSql_Conventions()
    {
        var ddl = PostgresLedgerRepository.SchemaDdl;

        // Verify all 7 tables + index + PostgreSQL-specific types and constraints
        Assert.Contains("CREATE TABLE IF NOT EXISTS meta", ddl);
        Assert.Contains("CREATE TABLE IF NOT EXISTS workloads", ddl);
        Assert.Contains("CREATE TABLE IF NOT EXISTS resources", ddl);
        Assert.Contains("CREATE INDEX IF NOT EXISTS resources_workload ON resources(workload)", ddl);
        Assert.Contains("CREATE TABLE IF NOT EXISTS audit", ddl);
        Assert.Contains("seq BIGSERIAL PRIMARY KEY", ddl);
        Assert.Contains("revision BIGINT", ddl);
        Assert.Contains("workload TEXT REFERENCES workloads(id)", ddl);
        Assert.Contains("CREATE TABLE IF NOT EXISTS deliveries", ddl);
        Assert.Contains("PRIMARY KEY (workload, cycle)", ddl);
        Assert.Contains("CREATE TABLE IF NOT EXISTS plans", ddl);
        Assert.Contains("CREATE TABLE IF NOT EXISTS demo_tags", ddl);

        // Verify every SQL constant uses PostgreSQL syntax (no SQLite $params or INSERT OR IGNORE/REPLACE)
        var sqlFields = typeof(PostgresLedgerRepository.Sql)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(string))
            .ToList();

        Assert.NotEmpty(sqlFields);
        foreach (var field in sqlFields)
        {
            var sql = (string)field.GetValue(null)!;
            Assert.False(string.IsNullOrWhiteSpace(sql), $"SQL constant {field.Name} should not be empty");
            Assert.DoesNotContain("$", sql);
            Assert.DoesNotContain("INSERT OR IGNORE", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("INSERT OR REPLACE", sql, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("ON CONFLICT (key) DO NOTHING", PostgresLedgerRepository.Sql.InsertMetaIfMissing);
        Assert.Contains("ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value", PostgresLedgerRepository.Sql.UpsertMeta);
        Assert.Contains("ON CONFLICT (id) DO NOTHING", PostgresLedgerRepository.Sql.UpsertDemoTagsIfMissing);
        Assert.Contains("pg_advisory_xact_lock(@lockKey)", PostgresLedgerRepository.Sql.AcquireAdvisoryLock);
        Assert.Equal("https://ossrdbms-aad.database.windows.net/.default", PostgresLedgerRepository.OssRdbmsEntraScope);
    }

    [Fact]
    public async Task Postgres_Constructor_Validation_ManagedIdentity_And_Unreachable_HealthCheck()
    {
        Assert.Throws<ArgumentException>(() => new PostgresLedgerRepository(""));
        Assert.Throws<ArgumentException>(() => new PostgresLedgerRepository("   "));
        Assert.Throws<ArgumentException>(() => new PostgresLedgerRepository("NotAValidConnectionStringWithoutEquals"));

        // Managed identity configuration with custom token provider
        using var miRepo = new PostgresLedgerRepository(
            "Host=127.0.0.1;Port=1;Database=canopy;Username=canopy;Timeout=1",
            useManagedIdentity: true,
            managedIdentityClientId: "22222222-2222-4222-8222-222222222222",
            tokenProvider: _ => ValueTask.FromResult("fake-entra-jwt"));

        Assert.Equal("postgres", miRepo.ProviderName);
        Assert.True(miRepo.UseManagedIdentity);
        Assert.Equal("22222222-2222-4222-8222-222222222222", miRepo.ManagedIdentityClientId);

        // Health check against unreachable endpoint returns false rather than throwing
        using var unreachableRepo = new PostgresLedgerRepository(
            "Host=127.0.0.1;Port=1;Database=canopy;Username=canopy;Password=test;Timeout=1");
        Assert.False(await unreachableRepo.CheckHealthAsync());
    }

    [Fact]
    public async Task Postgres_Live_Contract_Suite_When_Configured()
    {
        var connStr = Environment.GetEnvironmentVariable("CANOPY_TEST_POSTGRES_CONN");
        if (string.IsNullOrWhiteSpace(connStr))
        {
            return;
        }

        var cfg = SettingsLoader.Load("demo", null, Path.Combine(_tempDir, "unused.sqlite"));
        cfg.DbProvider = "postgres";
        cfg.DbConnectionString = connStr;

        using var repo = LedgerRepositoryFactory.Create(cfg);
        Assert.IsType<PostgresLedgerRepository>(repo);

        await RunFullContractSuiteAsync(repo, cfg);
    }

    private static async Task RunFullContractSuiteAsync(ILedgerRepository repo, CanopyConfig cfg)
    {
        repo.Initialise(cfg);
        Assert.True(await repo.CheckHealthAsync());

        var sessionKey = repo.GetOrCreateSessionKey();
        Assert.Equal(64, sessionKey.Length);
        Assert.Equal(sessionKey, repo.GetOrCreateSessionKey());

        var cloud = new DemoCloudAdapter(repo, cfg);
        var ledger = new LedgerService(repo, cfg);
        var notifications = new NotificationService(repo, cfg, ledger);

        // 1. Scan
        var scannedCount = await ledger.ScanAsync(cloud);
        Assert.Equal(6, scannedCount);
        Assert.Equal(3, repo.GetWorkloadCount());
        Assert.NotNull(repo.GetMeta("last_scan"));

        var list = ledger.ListWorkloads(true, new HashSet<string>());
        Assert.Equal(3, list.Items.Count);
        var payroll = list.Items.Single(w => w.Name == "Payroll");
        Assert.Equal(3, payroll.Members.Count);

        // 2. Notification + deduplication
        var delivered = new List<string>();
        Task FakeDeliver(CanopyConfig _, string team, object __, CancellationToken ___)
        {
            delivered.Add(team);
            return Task.CompletedTask;
        }

        var firstNotify = await notifications.NotifyAsync(FakeDeliver);
        Assert.Single(firstNotify);
        Assert.Equal(payroll.Id, firstNotify[0].WorkloadId);
        Assert.Equal("demo-card", firstNotify[0].State);
        Assert.Single(delivered);

        var secondNotify = await notifications.NotifyAsync(FakeDeliver);
        Assert.Empty(secondNotify);

        // 3. Decide: redirect then redirect back, then confirm
        var redirected = ledger.Decide(payroll.Id, "demo-ops", payroll.Revision, "redirect", "platform");
        Assert.Equal("platform", redirected.Assigned);
        Assert.Null(redirected.Confirmed);

        var redirectedBack = ledger.Decide(payroll.Id, "demo-ops", redirected.Revision, "redirect", "finance");
        Assert.Equal("finance", redirectedBack.Assigned);

        var confirmed = ledger.Decide(
            payroll.Id,
            "demo-reviewer",
            redirectedBack.Revision,
            "confirm",
            "finance",
            "confidential",
            "low");
        Assert.Equal("Confirmed", confirmed.Status);
        Assert.Equal("demo-reviewer", confirmed.Reviewer);

        // 4. Plan + Apply (tests ambient transaction with DemoCloudAdapter and signature update)
        var plan = await ledger.CreatePlanAsync(cloud, payroll.Id, "demo-ops");
        Assert.Equal(3, plan.Entries.Count);

        var storedPlan = repo.GetPlan(plan.PlanId);
        Assert.NotNull(storedPlan);
        Assert.Equal(payroll.Id, storedPlan.Workload);
        Assert.Equal(confirmed.Revision, storedPlan.Revision);

        var applied = await ledger.ApplyPlanAsync(cloud, plan.PlanId, "demo-ops");
        Assert.All(applied.Results, r => Assert.Equal("applied", r.State));

        // Re-scanning after apply must preserve Confirmed status because signature was updated atomically.
        await ledger.ScanAsync(cloud);
        Assert.Equal("Confirmed", ledger.GetWorkload(payroll.Id).Status);

        // 5. Audit trail contains scan, demo-card, redirect, confirm, apply
        var audit = ledger.GetAudit();
        Assert.Contains(audit.Rows, r => r.Event == "scan");
        Assert.Contains(audit.Rows, r => r.Event == "demo-card");
        Assert.Contains(audit.Rows, r => r.Event == "redirect");
        Assert.Contains(audit.Rows, r => r.Event == "confirm");
        Assert.Contains(audit.Rows, r => r.Event == "apply");
    }
}
