using System.Diagnostics;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RMS_BACKEND.Data;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Focused unit, engine-enforced READ_ONLY database, and isolated disposable-database subprocess CLI tests
/// for <see cref="RmsSchemaVerificationCli"/> (--verify-converged-schema).
/// Never connects to the original primary RMS database.
/// </summary>
public sealed class RmsSchemaVerificationCliTests
{
    private const string MasterConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;Encrypt=False;Pooling=False;";

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunBackendCliSubprocessAsync(
        string connectionString,
        params string[] cliArgs)
    {
        // Safety guard: never allow any test subprocess to target primary RMS.
        Assert.Contains("Database=RMS_EF_Test_", connectionString, StringComparison.Ordinal);
        Assert.DoesNotContain("Database=RMS;", connectionString, StringComparison.OrdinalIgnoreCase);

        var backendDll = typeof(RmsSchemaVerificationCli).Assembly.Location;
        Assert.True(File.Exists(backendDll), $"Backend assembly not found at '{backendDll}'.");

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(backendDll)!
        };
        psi.ArgumentList.Add(backendDll);
        foreach (var arg in cliArgs)
            psi.ArgumentList.Add(arg);
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["ConnectionStrings__DefaultConnection"] = connectionString;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet CLI subprocess.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await proc.WaitForExitAsync(cts.Token);
        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task SetDisposableDatabaseAccessAsync(string dbName, string alterClause)
    {
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(dbName);
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(MasterConnectionString);
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = $"ALTER DATABASE [{dbName}] SET {alterClause} WITH ROLLBACK IMMEDIATE;";
        await cmd.ExecuteNonQueryAsync();
    }

    [Trait("Category", "SchemaVerificationCli")]
    [Theory]
    [InlineData("--verify-converged-schema", "--apply-migrations")]
    [InlineData("--verify-converged-schema", "--adopt-existing-baseline")]
    [InlineData("--verify-converged-schema", "--apply-migrations", "--adopt-existing-baseline")]
    [InlineData("--verify-converged-schema", "--allow-disposable-database")]
    [InlineData("--verify-converged-schema", "--provision-initial-hr")]
    [InlineData("--verify-converged-schema", "--seed-demo-data")]
    [InlineData("--verify-converged-schema", "--unknown-flag")]
    public async Task Contradictory_or_extra_arguments_are_rejected_without_touching_database(params string[] args)
    {
        // ServiceProvider intentionally has NO ApplicationDbContext registered:
        // proving argument validation rejects contradictory invocations before DbContext or migrations are ever touched.
        await using var emptyServices = new ServiceCollection().BuildServiceProvider();
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.True(RmsSchemaVerificationCli.ShouldHandle(args));
        var exitCode = await RmsSchemaVerificationCli.RunAsync(args, emptyServices, stdout, stderr);

        Assert.Equal(2, exitCode);
        Assert.Empty(stdout.ToString());
        Assert.Contains("VERIFY_CONVERGED_SCHEMA FAILED", stderr.ToString(), StringComparison.Ordinal);
    }

    [Trait("Category", "SchemaVerificationCli")]
    [Fact]
    public void ShouldHandle_returns_false_for_existing_migration_and_adoption_cli_flags()
    {
        Assert.False(RmsSchemaVerificationCli.ShouldHandle(Array.Empty<string>()));
        Assert.False(RmsSchemaVerificationCli.ShouldHandle(["--apply-migrations"]));
        Assert.False(RmsSchemaVerificationCli.ShouldHandle(["--apply-migrations", "--adopt-existing-baseline"]));
        Assert.False(RmsSchemaVerificationCli.ShouldHandle(["--provision-initial-hr"]));
        Assert.False(RmsSchemaVerificationCli.ShouldHandle(["--seed-demo-data"]));
    }

    [Trait("Category", "SchemaVerificationCli")]
    [Fact]
    public async Task Valid_converged_disposable_database_returns_zero_even_when_SQL_Server_enforces_READ_ONLY()
    {
        await using var disposable = await IsolatedRmsDatabaseFixture.CreateFreshEmptyMigratedDatabaseAsync("CliReadOnly");
        // Mark the disposable database READ_ONLY at the SQL Server engine level:
        // any INSERT/UPDATE/DELETE/DDL/migration attempt would be physically rejected by SQL Server.
        await SetDisposableDatabaseAccessAsync(disposable.DatabaseName, "READ_ONLY");
        try
        {
            await using (var db = disposable.CreateDbContext())
            {
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                var exitCode = await RmsSchemaVerificationCli.RunWithContextAsync(db, stdout, stderr);

                Assert.Equal(0, exitCode);
                Assert.Contains("VERIFY_CONVERGED_SCHEMA PASS", stdout.ToString(), StringComparison.Ordinal);
                Assert.Empty(stderr.ToString());
                Assert.Empty(db.ChangeTracker.Entries());
            }

            // Full Program.cs subprocess invocation against the engine-enforced READ_ONLY database:
            // proves CLI dispatch succeeds (exit 0), performs zero writes, and exits immediately without starting Kestrel.
            var (procExit, procOut, procErr) = await RunBackendCliSubprocessAsync(
                disposable.ConnectionString,
                RmsSchemaVerificationCli.VerifyConvergedSchemaFlag);

            Assert.Equal(0, procExit);
            Assert.Contains("VERIFY_CONVERGED_SCHEMA PASS", procOut, StringComparison.Ordinal);
            Assert.Empty(procErr);
        }
        finally
        {
            await SetDisposableDatabaseAccessAsync(disposable.DatabaseName, "READ_WRITE");
        }
    }

    [Trait("Category", "SchemaVerificationCli")]
    [Fact]
    public async Task Structural_verification_errors_return_nonzero_with_diagnostics_and_do_not_repair_or_migrate()
    {
        await using var disposable = await IsolatedRmsDatabaseFixture.CreateFreshEmptyMigratedDatabaseAsync("CliFail");
        await using (var db = disposable.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP INDEX IX_Employees_ManagerId ON dbo.Employees;");
            await db.Database.ExecuteSqlRawAsync("CREATE VIEW dbo.v_UnexpectedCliView AS SELECT Id FROM dbo.Employees;");
        }

        var (procExit, procOut, procErr) = await RunBackendCliSubprocessAsync(
            disposable.ConnectionString,
            RmsSchemaVerificationCli.VerifyConvergedSchemaFlag);

        Assert.NotEqual(0, procExit);
        Assert.DoesNotContain("VERIFY_CONVERGED_SCHEMA PASS", procOut, StringComparison.Ordinal);
        Assert.Contains("VERIFY_CONVERGED_SCHEMA FAIL", procErr, StringComparison.Ordinal);
        Assert.Contains("Missing required index IX_Employees_ManagerId on dbo.Employees", procErr, StringComparison.Ordinal);
        Assert.Contains("Unexpected view dbo.v_UnexpectedCliView", procErr, StringComparison.Ordinal);

        // Confirm the CLI did NOT mutate or repair the schema or alter __EFMigrationsHistory.
        await using var verifyDb = disposable.CreateDbContext();
        var applied = (await verifyDb.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.Equal(new[] { RmsMigrationRunner.InitialMigrationId, RmsMigrationRunner.ConvergenceMigrationId }, applied);
        var errorsAfter = await RmsSchemaVerifier.VerifyConvergedAsync(verifyDb);
        Assert.Contains(errorsAfter, e => e.Contains("IX_Employees_ManagerId", StringComparison.Ordinal));
        Assert.Contains(errorsAfter, e => e.Contains("v_UnexpectedCliView", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerificationCli")]
    [Fact]
    public async Task Nonexistent_disposable_database_connection_failure_returns_nonzero_without_creating_database()
    {
        var nonexistentDb = $"RMS_EF_Test_CliMissing_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        var missingCs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(nonexistentDb);

        var (procExit, procOut, procErr) = await RunBackendCliSubprocessAsync(
            missingCs,
            RmsSchemaVerificationCli.VerifyConvergedSchemaFlag);

        Assert.NotEqual(0, procExit);
        Assert.DoesNotContain("VERIFY_CONVERGED_SCHEMA PASS", procOut, StringComparison.Ordinal);
        Assert.Contains("VERIFY_CONVERGED_SCHEMA ERROR", procErr, StringComparison.Ordinal);

        // Confirm the missing database was NOT created (no EnsureCreated / Migrate occurred).
        await using var master = new SqlConnection(MasterConnectionString);
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = "SELECT DB_ID(@name);";
        cmd.Parameters.AddWithValue("@name", nonexistentDb);
        Assert.Equal(DBNull.Value, await cmd.ExecuteScalarAsync());
    }

    [Trait("Category", "SchemaVerificationCli")]
    [Fact]
    public async Task Contradictory_cli_subprocess_flags_abort_before_migration_or_adoption_runs()
    {
        var nonexistentDb = $"RMS_EF_Test_CliConflict_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        var cs = IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(nonexistentDb);

        // Passing --verify-converged-schema alongside --apply-migrations must reject BEFORE --apply-migrations could create the DB.
        var (procExit, procOut, procErr) = await RunBackendCliSubprocessAsync(
            cs,
            RmsSchemaVerificationCli.VerifyConvergedSchemaFlag,
            "--apply-migrations",
            "--allow-disposable-database");

        Assert.Equal(2, procExit);
        Assert.DoesNotContain("VERIFY_CONVERGED_SCHEMA PASS", procOut, StringComparison.Ordinal);
        Assert.Contains("Contradictory CLI arguments", procErr, StringComparison.Ordinal);

        await using var master = new SqlConnection(MasterConnectionString);
        await master.OpenAsync();
        await using var cmd = master.CreateCommand();
        cmd.CommandText = "SELECT DB_ID(@name);";
        cmd.Parameters.AddWithValue("@name", nonexistentDb);
        Assert.Equal(DBNull.Value, await cmd.ExecuteScalarAsync());
    }
}
