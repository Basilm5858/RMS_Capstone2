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

public class RmsMigrationRunnerTests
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

    private static ServiceProvider BuildServices(string connectionString, string environmentName = "Development")
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connectionString
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHostEnvironment>(new StubHostEnvironment(environmentName));
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlServer(connectionString));
        return services.BuildServiceProvider();
    }

    private static string NewDisposableDbName(string tag)
    {
        var name = $"RMS_EF_Test_Run_{tag}_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(name);
        return name;
    }

    private static async Task CreateEmptyDatabaseAsync(string dbName)
    {
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(dbName);
        await using var master = new SqlConnection(MasterConnectionString);
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = $"CREATE DATABASE [{dbName}];";
        await cmd.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=RMS;Trusted_Connection=True", true)]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=Other;Trusted_Connection=True", true)]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=RMS;User Id=sa;Password=no", true)]
    [InlineData(@"Server=localhost;Database=RMS;Trusted_Connection=True", true)]
    [InlineData(@"Server=(localdb)\MSSQLLocalDB;Database=RMS;Trusted_Connection=True", false)]
    public void Migration_target_guard_rejects_unsafe_targets(string connectionString, bool isDevelopment)
    {
        if (connectionString.Contains("Database=RMS", StringComparison.Ordinal)
            && connectionString.Contains("Trusted_Connection=True", StringComparison.Ordinal)
            && !connectionString.Contains("User Id", StringComparison.Ordinal)
            && connectionString.StartsWith(@"Server=(localdb)\MSSQLLocalDB", StringComparison.Ordinal)
            && isDevelopment)
            RmsMigrationRunner.ValidateLocalDevelopmentTarget(connectionString, isDevelopment);
        else
            Assert.Throws<InvalidOperationException>(() => RmsMigrationRunner.ValidateLocalDevelopmentTarget(connectionString, isDevelopment));
    }

    [Fact]
    public void Disposable_database_requires_explicit_opt_in_and_name_prefix()
    {
        const string disposable = @"Server=(localdb)\MSSQLLocalDB;Database=RMS_EF_Test_Validation;Trusted_Connection=True";
        Assert.Throws<InvalidOperationException>(() => RmsMigrationRunner.ValidateLocalDevelopmentTarget(disposable, true));
        RmsMigrationRunner.ValidateLocalDevelopmentTarget(disposable, true, allowDisposableDatabase: true);
    }

    [Trait("Category", "MigrationRunner")]
    [Fact]
    public async Task CaseA_NonExistent_database_initializes_fresh_and_refuses_adoption()
    {
        var dbName = NewDisposableDbName("CaseA");
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName);
        await using var services = BuildServices(cs);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: true, allowDisposableDatabase: true));

            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true);

            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Contains(RmsMigrationRunner.InitialMigrationId, await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await RmsSchemaVerifier.VerifyAsync(db));
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "MigrationRunner")]
    [Fact]
    public async Task CaseB_PreCreated_empty_database_initializes_fresh_and_refuses_adoption()
    {
        var dbName = NewDisposableDbName("CaseB");
        await CreateEmptyDatabaseAsync(dbName);
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName);
        await using var services = BuildServices(cs);
        try
        {
            var adoptEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: true, allowDisposableDatabase: true));
            Assert.Contains("empty", adoptEx.Message, StringComparison.OrdinalIgnoreCase);

            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true);

            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Contains(RmsMigrationRunner.InitialMigrationId, await db.Database.GetAppliedMigrationsAsync());
            Assert.Empty(await RmsSchemaVerifier.VerifyAsync(db));
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "MigrationRunner")]
    [Fact]
    public async Task CaseC_Existing_legacy_RMS_requires_explicit_adoption_skips_Up_and_is_idempotent()
    {
        var dbName = NewDisposableDbName("CaseC");
        await CreateEmptyDatabaseAsync(dbName);
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName);
        await using var services = BuildServices(cs);
        try
        {
            // Initialize schema, then drop __EFMigrationsHistory to simulate an existing legacy RMS database.
            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true);
            using (var setupScope = services.CreateScope())
            {
                var setupDb = setupScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await setupDb.Database.ExecuteSqlRawAsync("DROP TABLE dbo.__EFMigrationsHistory;");
            }

            // Normal --apply-migrations must fail closed without touching the database.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true));

            // Explicit --adopt-existing-baseline verifies schema and records history without re-running Up().
            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: true, allowDisposableDatabase: true);

            using (var verifyScope = services.CreateScope())
            {
                var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var applied = (await verifyDb.Database.GetAppliedMigrationsAsync()).ToList();
                Assert.Single(applied, RmsMigrationRunner.InitialMigrationId);
                await verifyDb.Database.OpenConnectionAsync();
                try
                {
                    await using var verCmd = verifyDb.Database.GetDbConnection().CreateCommand();
                    verCmd.CommandText = "SELECT ProductVersion FROM dbo.__EFMigrationsHistory WHERE MigrationId = @id;";
                    var p = verCmd.CreateParameter();
                    p.ParameterName = "@id";
                    p.Value = RmsMigrationRunner.InitialMigrationId;
                    verCmd.Parameters.Add(p);
                    Assert.Equal("10.0.15", Convert.ToString(await verCmd.ExecuteScalarAsync()));
                }
                finally { await verifyDb.Database.CloseConnectionAsync(); }
            }

            // Second adoption must refuse cleanly.
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: true, allowDisposableDatabase: true));

            // Subsequent normal --apply-migrations must succeed as a no-op.
            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true);
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "MigrationRunner")]
    [Fact]
    public async Task CaseD_Partially_initialized_or_unknown_database_fails_closed_without_modifying_history()
    {
        var dbName = NewDisposableDbName("CaseD");
        await CreateEmptyDatabaseAsync(dbName);
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName);
        await using (var conn = new SqlConnection(cs))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE dbo.UnknownLegacyTable (Id int NOT NULL PRIMARY KEY);";
            await cmd.ExecuteNonQueryAsync();
        }

        await using var services = BuildServices(cs);
        try
        {
            // Normal --apply-migrations fails closed
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true));

            // Explicit adoption fails closed with structural verifier diagnostics (not SqlException!)
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: true, allowDisposableDatabase: true));
            Assert.Contains("Baseline adoption refused", ex.Message, StringComparison.Ordinal);
            Assert.Contains("Unexpected table dbo.UnknownLegacyTable", ex.Message, StringComparison.Ordinal);

            // Confirm __EFMigrationsHistory was NOT created
            await using var checkConn = new SqlConnection(cs);
            await checkConn.OpenAsync();
            await using var checkCmd = checkConn.CreateCommand();
            checkCmd.CommandText = "SELECT OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U');";
            Assert.Equal(DBNull.Value, await checkCmd.ExecuteScalarAsync());
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "MigrationRunner")]
    [Theory]
    [InlineData("CREATE VIEW dbo.v_UnexpectedAdoptionView AS SELECT Id FROM dbo.Employees;", "Unexpected view dbo.v_UnexpectedAdoptionView")]
    [InlineData("CREATE PROCEDURE dbo.usp_UnexpectedAdoptionProc AS BEGIN SET NOCOUNT ON; SELECT 1; END;", "Unexpected stored procedure dbo.usp_UnexpectedAdoptionProc")]
    [InlineData("CREATE TYPE dbo.UnexpectedAdoptionType FROM nvarchar(50) NOT NULL;", "Unexpected user-defined type dbo.UnexpectedAdoptionType")]
    [InlineData("CREATE TRIGGER trg_UnexpectedAdoptionDbTrigger ON DATABASE FOR CREATE_TABLE AS BEGIN SET NOCOUNT ON; END;", "Unexpected database-level trigger trg_UnexpectedAdoptionDbTrigger")]
    [InlineData("CREATE TABLE dbo.UnexpectedAdoptionTable (Id int NOT NULL PRIMARY KEY);", "Unexpected table dbo.UnexpectedAdoptionTable")]
    public async Task CaseC_Adoption_refuses_valid_schema_with_unexpected_database_objects(string ddl, string expectedDiagnostic)
    {
        var dbName = NewDisposableDbName("UnexpObj");
        await CreateEmptyDatabaseAsync(dbName);
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName);
        await using var services = BuildServices(cs);
        try
        {
            // Create a valid RMS schema, drop __EFMigrationsHistory to mimic legacy RMS, then add one unexpected object.
            await RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: false, allowDisposableDatabase: true);
            await using (var conn = new SqlConnection(cs))
            {
                await conn.OpenAsync();
                await using (var dropHist = conn.CreateCommand())
                {
                    dropHist.CommandText = "DROP TABLE dbo.__EFMigrationsHistory;";
                    await dropHist.ExecuteNonQueryAsync();
                }
                await using (var addObj = conn.CreateCommand())
                {
                    addObj.CommandText = ddl;
                    await addObj.ExecuteNonQueryAsync();
                }
            }

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RmsMigrationRunner.RunAsync(services, adoptExistingBaseline: true, allowDisposableDatabase: true));
            Assert.Contains("Baseline adoption refused", ex.Message, StringComparison.Ordinal);
            Assert.Contains(expectedDiagnostic, ex.Message, StringComparison.Ordinal);

            // Confirm __EFMigrationsHistory was NOT created.
            await using var checkConn = new SqlConnection(cs);
            await checkConn.OpenAsync();
            await using var checkCmd = checkConn.CreateCommand();
            checkCmd.CommandText = "SELECT OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U');";
            Assert.Equal(DBNull.Value, await checkCmd.ExecuteScalarAsync());
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "MigrationRunner")]
    [Fact]
    public async Task Initial_baseline_Down_throws_NotSupportedException_and_preserves_all_tables()
    {
        await using var disposable = await IsolatedRmsDatabaseFixture.CreateFreshEmptyMigratedDatabaseAsync("DownGuard");
        await using var db = disposable.CreateDbContext();
        Assert.StartsWith("RMS_EF_Test_", db.Database.GetDbConnection().Database, StringComparison.Ordinal);

        var migrator = db.GetService<IMigrator>();
        var ex = await Assert.ThrowsAsync<NotSupportedException>(() => migrator.MigrateAsync("0"));
        Assert.Contains("non-reversible", ex.Message, StringComparison.OrdinalIgnoreCase);

        // Confirm zero destructive DDL ran: all 9 tables, constraints, triggers, and history remain intact.
        Assert.Contains(RmsMigrationRunner.InitialMigrationId, await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await RmsSchemaVerifier.VerifyAsync(db));
    }
}
