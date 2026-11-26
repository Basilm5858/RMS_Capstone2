using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace RMS_BACKEND.Data;

/// <summary>Explicit, development-only EF migration and legacy-baseline adoption entry point.</summary>
public static class RmsMigrationRunner
{
    public const string InitialMigrationId = "20261125205907_InitialRmsSchema";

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
            if (!adoptExistingBaseline)
                throw new InvalidOperationException("Existing RMS has no EF history. Review the backup and inventory, then rerun with --apply-migrations --adopt-existing-baseline. The initial migration will not be executed.");

            var errors = await RmsSchemaVerifier.VerifyAsync(db);
            if (errors.Count != 0)
                throw new InvalidOperationException("Baseline adoption refused:\n - " + string.Join("\n - ", errors));

            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE [__EFMigrationsHistory] ([MigrationId] nvarchar(150) NOT NULL CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY, [ProductVersion] nvarchar(32) NOT NULL);");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES ({0}, {1});",
                InitialMigrationId, "10.0.2");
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
}
