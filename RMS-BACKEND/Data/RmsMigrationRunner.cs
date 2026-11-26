using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace RMS_BACKEND.Data;

/// <summary>Explicit, development-only EF migration and legacy-baseline adoption entry point.</summary>
public static class RmsMigrationRunner
{
    public const string InitialMigrationId = "20261125205907_InitialRmsSchema";
    public const string ConvergenceMigrationId = "20261126160943_ConvergeRmsSchema";

    public static void ValidateLocalDevelopmentTarget(string connectionString, bool isDevelopment, bool allowDisposableDatabase = false)
    {
        var cs = new SqlConnectionStringBuilder(connectionString);
        var allowedCatalog = string.Equals(cs.InitialCatalog, "RMS", StringComparison.OrdinalIgnoreCase)
            || (allowDisposableDatabase && cs.InitialCatalog.StartsWith("RMS_EF_Test_", StringComparison.OrdinalIgnoreCase));
        if (!isDevelopment || !string.Equals(cs.DataSource, @"(localdb)\MSSQLLocalDB", StringComparison.OrdinalIgnoreCase)
            || !allowedCatalog
            || !cs.IntegratedSecurity || !string.IsNullOrWhiteSpace(cs.UserID)
            || !string.IsNullOrWhiteSpace(cs.Password) || !string.IsNullOrWhiteSpace(cs.AttachDBFilename))
            throw new InvalidOperationException("Migration commands are restricted to Development and the integrated-security (localdb)\\MSSQLLocalDB/RMS connection.");
    }

    public static async Task RunAsync(IServiceProvider services, bool adoptExistingBaseline, bool allowDisposableDatabase = false)
    {
        using var scope = services.CreateScope();
        var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("DefaultConnection is missing.");
        ValidateLocalDevelopmentTarget(connectionString, environment.IsDevelopment(), allowDisposableDatabase);

        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var exists = await db.Database.CanConnectAsync();

        // Case A: Database does not exist yet
        if (!exists)
        {
            if (adoptExistingBaseline)
                throw new InvalidOperationException("Baseline adoption requires an existing, verified RMS database.");
            await db.Database.MigrateAsync();
            return;
        }

        var hasHistoryTable = await HasHistoryTableAsync(db);
        if (!hasHistoryTable)
        {
            var userObjectCount = await CountUserSchemaObjectsAsync(db);

            // Case B: Database exists, has no migration history, and contains zero user-defined schema objects
            if (userObjectCount == 0)
            {
                if (adoptExistingBaseline)
                    throw new InvalidOperationException("Baseline adoption refused: database is empty (contains zero user schema objects). Run --apply-migrations without --adopt-existing-baseline for fresh initialization.");
                await db.Database.MigrateAsync();
                return;
            }

            // Case C / D: Database contains user objects without __EFMigrationsHistory
            if (!adoptExistingBaseline)
                throw new InvalidOperationException($"Existing database contains {userObjectCount} user schema object(s) with no EF history. Review the backup and schema inventory, then rerun with --apply-migrations --adopt-existing-baseline if this is the legacy RMS database. The initial migration will not be executed.");

            var errors = await RmsSchemaVerifier.VerifyBaselineAsync(db);
            if (errors.Count != 0)
                throw new InvalidOperationException("Baseline adoption refused:\n - " + string.Join("\n - ", errors));

            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE [__EFMigrationsHistory] ([MigrationId] nvarchar(150) NOT NULL CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY, [ProductVersion] nvarchar(32) NOT NULL);");
            var efProductVersion = typeof(DbContext).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?
                .Split('+')[0] ?? "10.0.15";
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES ({0}, {1});",
                InitialMigrationId, efProductVersion);
            await transaction.CommitAsync();
            return;
        }

        if (adoptExistingBaseline)
            throw new InvalidOperationException("Baseline adoption is only valid when __EFMigrationsHistory is absent.");
        var appliedMigrations = await db.Database.GetAppliedMigrationsAsync();
        if (!appliedMigrations.Contains(InitialMigrationId))
            throw new InvalidOperationException("EF history exists but does not contain the RMS initial baseline. Refusing to run migrations.");
        await db.Database.MigrateAsync();
    }

    private static async Task<bool> HasHistoryTableAsync(ApplicationDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT CASE WHEN OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL THEN 0 ELSE 1 END;";
            return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static async Task<int> CountUserSchemaObjectsAsync(ApplicationDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                SELECT
                    (SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0) +
                    (SELECT COUNT(*) FROM sys.views WHERE is_ms_shipped = 0) +
                    (SELECT COUNT(*) FROM sys.sequences WHERE is_ms_shipped = 0) +
                    (SELECT COUNT(*) FROM sys.procedures WHERE is_ms_shipped = 0) +
                    (SELECT COUNT(*) FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('FN', 'IF', 'TF', 'SN')) +
                    (SELECT COUNT(*) FROM sys.triggers WHERE parent_class = 0 AND is_ms_shipped = 0) +
                    (SELECT COUNT(*) FROM sys.types WHERE is_user_defined = 1);
                """;
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }
}
