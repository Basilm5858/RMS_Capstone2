using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using RMS_BACKEND.Data;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Dual-path schema convergence tests proving fresh EF databases and adopted legacy RMS
/// databases converge through 20261126160943_ConvergeRmsSchema to identical logical schema
/// metadata while preserving all business data, LoginAttempts rows, sequences, identity state,
/// and path-native physical constraint names.
/// </summary>
public sealed class RmsSchemaConvergenceTests
{
    private const string MasterConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;Encrypt=False;Pooling=False;";

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "RMS-BACKEND.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static ServiceProvider BuildServices(string connectionString)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment("Development"));
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(connectionString));
        return services.BuildServiceProvider();
    }

    private static string NewDisposableDbName(string tag)
    {
        var name = $"RMS_EF_Test_Conv_{tag}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(name);
        return name;
    }

    private static string FindLegacyBackupPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "outputs", "RMS_pre_ef_baseline_20261125_225528.bak");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate outputs/RMS_pre_ef_baseline_20261125_225528.bak from test output directory.");
    }

    private static async Task RestoreBackupToDisposableDbAsync(string backupPath, string dbName)
    {
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(dbName);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var mdf = Path.Combine(userProfile, $"{dbName}.mdf");
        var ldf = Path.Combine(userProfile, $"{dbName}_log.ldf");
        await using var master = new SqlConnection(MasterConnectionString);
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = $"""
            RESTORE DATABASE [{dbName}]
            FROM DISK = @bak
            WITH MOVE N'RMS' TO @mdf, MOVE N'RMS_log' TO @ldf, RECOVERY, REPLACE;
            """;
        cmd.Parameters.AddWithValue("@bak", backupPath);
        cmd.Parameters.AddWithValue("@mdf", mdf);
        cmd.Parameters.AddWithValue("@ldf", ldf);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record NormalizedSchemaMetadata(
        List<string> Tables,
        List<string> Columns,
        List<string> PrimaryKeys,
        List<string> ForeignKeys,
        List<string> Checks,
        List<string> Defaults,
        List<string> Sequences,
        List<string> Triggers,
        List<string> NonUniqueCodeNonClusteredIndexes,
        bool HasUnfilteredEmployeesCodeUniqueness);

    private static async Task<NormalizedSchemaMetadata> CaptureNormalizedSchemaMetadataAsync(string connectionString)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();

        async Task<List<string>> QueryRowsAsync(string sql)
        {
            var lines = new List<string>();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var parts = new string[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                    parts[i] = reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "";
                lines.Add(string.Join("|", parts));
            }
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            return lines;
        }

        var tables = await QueryRowsAsync("""
            SELECT SCHEMA_NAME(schema_id), name
            FROM sys.tables
            WHERE is_ms_shipped = 0 AND name <> N'__EFMigrationsHistory';
            """);

        var columns = await QueryRowsAsync("""
            SELECT t.name, c.name, tp.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types tp ON tp.user_type_id = c.user_type_id
            WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name <> N'__EFMigrationsHistory';
            """);

        var pks = await QueryRowsAsync("""
            SELECT t.name,
                ISNULL((SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                        FROM sys.index_columns ic
                        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0), '')
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
            WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name <> N'__EFMigrationsHistory';
            """);

        // Name-agnostic logical FK relationships (preserving legacy vs EF physical names)
        var fks = await QueryRowsAsync("""
            SELECT OBJECT_NAME(fk.parent_object_id),
                   COL_NAME(fkc.parent_object_id, fkc.parent_column_id),
                   OBJECT_NAME(fk.referenced_object_id),
                   COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id),
                   fk.delete_referential_action_desc,
                   fk.is_disabled
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            WHERE OBJECT_SCHEMA_NAME(fk.parent_object_id) = N'dbo';
            """);

        var checks = (await QueryRowsAsync("""
            SELECT OBJECT_NAME(cc.parent_object_id), cc.name, cc.is_disabled, cc.is_not_trusted, cc.definition
            FROM sys.check_constraints cc
            WHERE OBJECT_SCHEMA_NAME(cc.parent_object_id) = N'dbo';
            """))
            .Select(line => line.Replace(" ", "", StringComparison.Ordinal))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Normalize semantically identical bit default '((0))' vs '(CONVERT([bit],(0)))' in C#
        var defaults = (await QueryRowsAsync("""
            SELECT OBJECT_NAME(d.parent_object_id), c.name, d.definition
            FROM sys.default_constraints d
            JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
            WHERE OBJECT_SCHEMA_NAME(d.parent_object_id) = N'dbo';
            """))
            .Select(line => line.Replace("|(CONVERT([bit],(0)))", "|((0))", StringComparison.Ordinal))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sequences = await QueryRowsAsync("""
            SELECT name, TYPE_NAME(system_type_id), CAST(start_value AS bigint), CAST(increment AS bigint)
            FROM sys.sequences
            WHERE schema_id = SCHEMA_ID(N'dbo');
            """);

        var triggers = await QueryRowsAsync("""
            SELECT OBJECT_NAME(tr.parent_id), tr.name, tr.is_disabled, tr.is_instead_of_trigger,
                   ISNULL((SELECT STRING_AGG(te.type_desc, ',') WITHIN GROUP (ORDER BY te.type_desc)
                           FROM sys.trigger_events te WHERE te.object_id = tr.object_id), '')
            FROM sys.triggers tr
            WHERE tr.parent_class = 1 AND OBJECT_SCHEMA_NAME(tr.parent_id) = N'dbo';
            """);

        var indexes = await QueryRowsAsync("""
            SELECT t.name, i.name, i.is_unique,
                   ISNULL((SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                           FROM sys.index_columns ic
                           JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0), ''),
                   ISNULL((SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.index_column_id)
                           FROM sys.index_columns ic
                           JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                           WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1), ''),
                   ISNULL(i.filter_definition, '')
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id > 0 AND i.name IS NOT NULL
            WHERE t.schema_id = SCHEMA_ID(N'dbo')
              AND t.name <> N'__EFMigrationsHistory'
              AND i.is_primary_key = 0
              AND NOT (t.name = N'Employees' AND i.is_unique = 1 AND i.filter_definition IS NULL
                       AND (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                            FROM sys.index_columns ic
                            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                            WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'Code');
            """);

        await using var codeCmd = conn.CreateCommand();
        codeCmd.CommandText = """
            SELECT COUNT(*)
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id
            WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name = N'Employees'
              AND i.is_unique = 1 AND i.is_primary_key = 0 AND i.filter_definition IS NULL
              AND (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                   FROM sys.index_columns ic
                   JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                   WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) = N'Code';
            """;
        var hasUniqueCode = Convert.ToInt32(await codeCmd.ExecuteScalarAsync()) > 0;

        return new NormalizedSchemaMetadata(tables, columns, pks, fks, checks, defaults, sequences, triggers, indexes, hasUniqueCode);
    }

    private static async Task<Dictionary<string, (int Count, int? Checksum)>> CaptureTableDataSnapshotAsync(string connectionString)
    {
        string[] tables =
        [
            "AuthSessions", "EmployeeLevels", "Employees", "LoginAttempts",
            "MedicalDocuments", "RequestDecisionAudit", "Statuses", "Transactions", "TransactionTypes"
        ];
        var snapshot = new Dictionary<string, (int Count, int? Checksum)>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        foreach (var table in tables)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.[{table}];";
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            var count = reader.GetInt32(0);
            int? checksum = reader.IsDBNull(1) ? null : reader.GetInt32(1);
            snapshot[table] = (count, checksum);
        }
        return snapshot;
    }

    [Trait("Category", "SchemaConvergence")]
    [Fact]
    public async Task Fresh_and_restored_legacy_databases_converge_to_identical_schema_and_preserve_all_data()
    {
        var freshDbName = NewDisposableDbName("Fresh");
        var legacyDbName = NewDisposableDbName("Legacy");
        var freshCs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(freshDbName);
        var legacyCs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(legacyDbName);
        var backupPath = FindLegacyBackupPath();

        await using var freshServices = BuildServices(freshCs);
        await using var legacyServices = BuildServices(legacyCs);
        try
        {
            // --- PATH A: Fresh empty EF database ---
            await RmsMigrationRunner.RunAsync(freshServices, adoptExistingBaseline: false, allowDisposableDatabase: true);
            // Re-running normal migration must be a clean no-op
            await RmsMigrationRunner.RunAsync(freshServices, adoptExistingBaseline: false, allowDisposableDatabase: true);

            using (var freshScope = freshServices.CreateScope())
            {
                var freshDb = freshScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var appliedFresh = (await freshDb.Database.GetAppliedMigrationsAsync()).ToList();
                Assert.Equal(new[] { RmsMigrationRunner.InitialMigrationId, RmsMigrationRunner.ConvergenceMigrationId }, appliedFresh);
                Assert.Empty(await RmsSchemaVerifier.VerifyConvergedAsync(freshDb));
            }

            // Confirm EF-native constraint names are preserved on the fresh path (not cosmetically renamed)
            await using (var freshConn = new SqlConnection(freshCs))
            {
                await freshConn.OpenAsync();
                await using var cmd = freshConn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                        (SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name = N'IX_Employees_Code' AND is_unique = 1),
                        (SELECT COUNT(*) FROM sys.foreign_keys WHERE name = N'FK_AuthSessions_Employees_EmployeeId');
                    """;
                await using var r = await cmd.ExecuteReaderAsync();
                await r.ReadAsync();
                Assert.Equal(1, r.GetInt32(0));
                Assert.Equal(1, r.GetInt32(1));
            }

            // --- PATH B: Restored legacy RMS backup ---
            await RestoreBackupToDisposableDbAsync(backupPath, legacyDbName);

            // Seed a synthetic LoginAttempts row BEFORE adoption/convergence to prove existing LoginAttempts data is preserved
            var testHash = SHA256.HashData(Encoding.UTF8.GetBytes("CONVERGENCE_TEST_ACCOUNT"));
            var testWindow = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
            await using (var preConn = new SqlConnection(legacyCs))
            {
                await preConn.OpenAsync();
                await using var ins = preConn.CreateCommand();
                ins.CommandText = "INSERT INTO dbo.LoginAttempts (AccountHash, WindowStartUtc, AttemptCount) VALUES (@h, @w, 3);";
                ins.Parameters.Add("@h", System.Data.SqlDbType.VarBinary, 32).Value = testHash;
                ins.Parameters.AddWithValue("@w", testWindow);
                await ins.ExecuteNonQueryAsync();
            }

            // Capture pre-convergence data snapshot, sequence values, Statuses identity, and legacy physical constraint names
            var preData = await CaptureTableDataSnapshotAsync(legacyCs);
            long preEmpSeq, preTxnSeq;
            decimal preStatusesIdent;
            string legacyCodeConstraintName, legacyAuthFkName;
            await using (var preConn = new SqlConnection(legacyCs))
            {
                await preConn.OpenAsync();
                await using var cmd = preConn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                        (SELECT CAST(current_value AS bigint) FROM sys.sequences WHERE name = N'RMS_EmployeeIdSequence'),
                        (SELECT CAST(current_value AS bigint) FROM sys.sequences WHERE name = N'RMS_TransactionIdSequence'),
                        CAST(IDENT_CURRENT(N'dbo.Statuses') AS decimal(18,0)),
                        (SELECT TOP 1 name FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.Employees') AND type = 'UQ'),
                        (SELECT TOP 1 name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.AuthSessions'));
                    """;
                await using var r = await cmd.ExecuteReaderAsync();
                await r.ReadAsync();
                preEmpSeq = r.GetInt64(0);
                preTxnSeq = r.GetInt64(1);
                preStatusesIdent = r.GetDecimal(2);
                legacyCodeConstraintName = r.GetString(3);
                legacyAuthFkName = r.GetString(4);
            }

            // Step B1: Hardened baseline adoption (records InitialRmsSchema only)
            await RmsMigrationRunner.RunAsync(legacyServices, adoptExistingBaseline: true, allowDisposableDatabase: true);
            using (var postAdoptScope = legacyServices.CreateScope())
            {
                var db = postAdoptScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                Assert.Single(await db.Database.GetAppliedMigrationsAsync(), RmsMigrationRunner.InitialMigrationId);
                Assert.Empty(await RmsSchemaVerifier.VerifyBaselineAsync(db));
            }

            // Step B2: Normal forward migration applies ConvergeRmsSchema
            await RmsMigrationRunner.RunAsync(legacyServices, adoptExistingBaseline: false, allowDisposableDatabase: true);
            // Step B3: Re-running migration is a clean no-op
            await RmsMigrationRunner.RunAsync(legacyServices, adoptExistingBaseline: false, allowDisposableDatabase: true);

            using (var postConvScope = legacyServices.CreateScope())
            {
                var db = postConvScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var appliedLegacy = (await db.Database.GetAppliedMigrationsAsync()).ToList();
                Assert.Equal(new[] { RmsMigrationRunner.InitialMigrationId, RmsMigrationRunner.ConvergenceMigrationId }, appliedLegacy);
                Assert.Empty(await RmsSchemaVerifier.VerifyConvergedAsync(db));

                // Verify EF LoginAttempts DbSet can read the preserved pre-existing LoginAttempts row
                var preservedAttempt = await db.LoginAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(a => a.AccountHash == testHash);
                Assert.NotNull(preservedAttempt);
                Assert.Equal(3, preservedAttempt!.AttemptCount);
                Assert.Equal(testWindow, preservedAttempt.WindowStartUtc);
            }

            // Verify 100% data preservation across all 9 tables, sequences, identity state, and legacy physical constraint names
            var postData = await CaptureTableDataSnapshotAsync(legacyCs);
            Assert.Equal(preData, postData);

            await using (var postConn = new SqlConnection(legacyCs))
            {
                await postConn.OpenAsync();
                await using var cmd = postConn.CreateCommand();
                cmd.CommandText = """
                    SELECT
                        (SELECT CAST(current_value AS bigint) FROM sys.sequences WHERE name = N'RMS_EmployeeIdSequence'),
                        (SELECT CAST(current_value AS bigint) FROM sys.sequences WHERE name = N'RMS_TransactionIdSequence'),
                        CAST(IDENT_CURRENT(N'dbo.Statuses') AS decimal(18,0)),
                        (SELECT TOP 1 name FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.Employees') AND type = 'UQ'),
                        (SELECT TOP 1 name FROM sys.foreign_keys WHERE parent_object_id = OBJECT_ID(N'dbo.AuthSessions')),
                        (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.Employees') AND name = N'CK_RMS_Employees_EmploymentDate' AND is_disabled = 0 AND is_not_trusted = 0);
                    """;
                await using var r = await cmd.ExecuteReaderAsync();
                await r.ReadAsync();
                Assert.Equal(preEmpSeq, r.GetInt64(0));
                Assert.Equal(preTxnSeq, r.GetInt64(1));
                Assert.Equal(preStatusesIdent, r.GetDecimal(2));
                Assert.Equal(legacyCodeConstraintName, r.GetString(3));
                Assert.Equal(legacyAuthFkName, r.GetString(4));
                Assert.Equal(1, r.GetInt32(5));
            }

            // --- DUAL-PATH SCHEMA METADATA EQUIVALENCE ---
            var freshMeta = await CaptureNormalizedSchemaMetadataAsync(freshCs);
            var legacyMeta = await CaptureNormalizedSchemaMetadataAsync(legacyCs);

            Assert.Equal(freshMeta.Tables, legacyMeta.Tables);
            Assert.Equal(freshMeta.Columns, legacyMeta.Columns);
            Assert.Equal(freshMeta.PrimaryKeys, legacyMeta.PrimaryKeys);
            Assert.Equal(freshMeta.ForeignKeys, legacyMeta.ForeignKeys);
            Assert.Equal(freshMeta.Checks, legacyMeta.Checks);
            Assert.Equal(freshMeta.Defaults, legacyMeta.Defaults);
            Assert.Equal(freshMeta.Sequences, legacyMeta.Sequences);
            Assert.Equal(freshMeta.Triggers, legacyMeta.Triggers);
            Assert.Equal(freshMeta.NonUniqueCodeNonClusteredIndexes, legacyMeta.NonUniqueCodeNonClusteredIndexes);
            Assert.Equal(8, freshMeta.NonUniqueCodeNonClusteredIndexes.Count);
            Assert.True(freshMeta.HasUnfilteredEmployeesCodeUniqueness);
            Assert.True(legacyMeta.HasUnfilteredEmployeesCodeUniqueness);
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(freshDbName);
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(legacyDbName);
        }
    }

    [Trait("Category", "SchemaConvergence")]
    [Fact]
    public async Task Convergence_handles_missing_approved_index_and_preexisting_approved_index_idempotently()
    {
        var dbName = NewDisposableDbName("MixedIdx");
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName);
        await using (var master = new SqlConnection(MasterConnectionString))
        {
            await master.OpenAsync();
            await using var createCmd = master.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE [{dbName}];";
            await createCmd.ExecuteNonQueryAsync();
        }
        await using var services = BuildServices(cs);
        try
        {
            // Apply ONLY InitialRmsSchema first
            using (var scope = services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(RmsMigrationRunner.InitialMigrationId);
            }

            // Simulate a mixed state:
            // - Drop approved IX_Employees_DepartmentID (missing approved index -> must be created)
            // - Keep approved IX_Employees_ManagerId (pre-existing approved index -> must be preserved without error)
            // - Pre-drop IX_RequestDecisionAudit_TransactionId1 (already absent unapproved index -> must not fail)
            // - Leave remaining 5 unapproved convention indexes present -> must be dropped
            await using (var conn = new SqlConnection(cs))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    DROP INDEX IX_Employees_DepartmentID ON dbo.Employees;
                    DROP INDEX IX_RequestDecisionAudit_TransactionId1 ON dbo.RequestDecisionAudit;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            // Apply ConvergeRmsSchema via normal runner
            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true);

            using var verifyScope = services.CreateScope();
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Empty(await RmsSchemaVerifier.VerifyConvergedAsync(verifyDb));
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "SchemaConvergence")]
    [Fact]
    public async Task Convergence_Down_throws_NotSupportedException_and_preserves_baseline_objects()
    {
        await using var disposable = await IsolatedRmsDatabaseFixture.CreateFreshEmptyMigratedDatabaseAsync("ConvDown");
        await using var db = disposable.CreateDbContext();
        Assert.StartsWith("RMS_EF_Test_", db.Database.GetDbConnection().Database, StringComparison.Ordinal);

        var migrator = db.GetService<IMigrator>();
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() =>
            migrator.MigrateAsync(RmsMigrationRunner.InitialMigrationId));
        Assert.Contains("non-reversible", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Confirm zero objects were dropped and both migrations remain applied
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.Equal(new[] { RmsMigrationRunner.InitialMigrationId, RmsMigrationRunner.ConvergenceMigrationId }, applied);
        Assert.Empty(await RmsSchemaVerifier.VerifyConvergedAsync(db));
    }
}
