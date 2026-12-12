using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using RMS_BACKEND.Data;
using Xunit;

namespace RMS_BACKEND.Tests;

/// <summary>
/// Isolated disposable-database negative and positive tests for RmsSchemaVerifier.
/// Every schema mutation runs inside a rolled-back transaction on a uniquely named RMS_EF_Test_* DB.
/// </summary>
public sealed class VerifierDatabaseFixture : IAsyncLifetime
{
    public DisposableIsolatedDatabase Database { get; private set; } = null!;

    public async Task InitializeAsync() =>
        Database = await IsolatedRmsDatabaseFixture.CreateFreshEmptyMigratedDatabaseAsync("Verifier");

    public async Task DisposeAsync()
    {
        if (Database is not null)
            await Database.DisposeAsync();
    }
}

public sealed class RmsSchemaVerifierTests(VerifierDatabaseFixture fixture) : IClassFixture<VerifierDatabaseFixture>
{
    private async Task<IReadOnlyList<string>> VerifyAfterRolledBackMutationAsync(params string[] ddlStatements)
    {
        await using var db = fixture.Database.CreateDbContext();
        Assert.StartsWith("RMS_EF_Test_", db.Database.GetDbConnection().Database, StringComparison.Ordinal);
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            foreach (var sql in ddlStatements)
                await db.Database.ExecuteSqlRawAsync(sql);
            return await RmsSchemaVerifier.VerifyAsync(db);
        }
        finally
        {
            if (tx.GetDbTransaction().Connection is not null)
                await tx.RollbackAsync();
        }
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Clean_migrated_schema_passes_full_structural_verification()
    {
        await using var db = fixture.Database.CreateDbContext();
        Assert.Empty(await RmsSchemaVerifier.VerifyAsync(db));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Empty_database_returns_diagnostics_without_throwing_SqlException()
    {
        var dbName = $"RMS_EF_Test_VerEmpty_{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid().ToString("N")[..8]}";
        IsolatedRmsDatabaseFixture.AssertSafeDisposableDatabaseName(dbName);
        const string masterCs = @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;Encrypt=False;Pooling=False;";
        await using (var master = new SqlConnection(masterCs))
        {
            await master.OpenAsync();
            await using var cmd = master.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE [{dbName}];";
            await cmd.ExecuteNonQueryAsync();
        }
        try
        {
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlServer(IsolatedRmsDatabaseFixture.BuildLocalDbConnectionString(dbName))
                .Options;
            await using var db = new ApplicationDbContext(options);
            var errors = await RmsSchemaVerifier.VerifyAsync(db);
            Assert.NotEmpty(errors);
            Assert.Contains(errors, e => e.Contains("Missing table dbo.TransactionTypes.", StringComparison.Ordinal));
            Assert.Contains(errors, e => e.Contains("Missing table dbo.Employees.", StringComparison.Ordinal));
            Assert.Contains(errors, e => e.Contains("Missing sequence dbo.RMS_EmployeeIdSequence.", StringComparison.Ordinal));
        }
        finally
        {
            await IsolatedRmsDatabaseFixture.DropOwnedDatabaseAsync(dbName);
        }
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_required_table()
    {
        var errors = await VerifyAfterRolledBackMutationAsync("DROP TABLE dbo.LoginAttempts;");
        Assert.Contains(errors, e => e.Contains("Missing table dbo.LoginAttempts", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_required_column()
    {
        var errors = await VerifyAfterRolledBackMutationAsync("ALTER TABLE dbo.Employees DROP COLUMN Name;");
        Assert.Contains(errors, e => e.Contains("Missing column dbo.Employees.Name", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_wrong_SQL_type()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.TransactionTypes DROP CONSTRAINT CK_RMS_TransactionTypes_Unit;",
            "ALTER TABLE dbo.TransactionTypes ALTER COLUMN Unit int NOT NULL;");
        Assert.Contains(errors, e => e.Contains("Column dbo.TransactionTypes.Unit type mismatch", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_wrong_column_length()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.Transactions ALTER COLUMN ResponseMessage nvarchar(500) NULL;");
        Assert.Contains(errors, e => e.Contains("Column dbo.Transactions.ResponseMessage type mismatch", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_wrong_nullability()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.Employees ALTER COLUMN Name nvarchar(200) NULL;");
        Assert.Contains(errors, e => e.Contains("Column dbo.Employees.Name nullability mismatch", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_primary_key()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.LoginAttempts DROP CONSTRAINT PK_LoginAttempts;");
        Assert.Contains(errors, e => e.Contains("Missing primary key on dbo.LoginAttempts", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_foreign_key()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.AuthSessions DROP CONSTRAINT FK_AuthSessions_Employees_EmployeeId;");
        Assert.Contains(errors, e => e.Contains("Missing foreign key dbo.AuthSessions.EmployeeId -> dbo.Employees.Id", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_wrong_foreign_key_delete_action()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.AuthSessions DROP CONSTRAINT FK_AuthSessions_Employees_EmployeeId;",
            "ALTER TABLE dbo.AuthSessions ADD CONSTRAINT FK_AuthSessions_Employees_EmployeeId FOREIGN KEY (EmployeeId) REFERENCES dbo.Employees(Id) ON DELETE CASCADE;");
        Assert.Contains(errors, e => e.Contains("Foreign key dbo.AuthSessions.EmployeeId delete action mismatch", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_check_constraint()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.Transactions DROP CONSTRAINT CK_RMS_Transactions_Dates;");
        Assert.Contains(errors, e => e.Contains("Missing check constraint CK_RMS_Transactions_Dates", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_disabled_and_untrusted_check_constraint()
    {
        var disabledErrors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.Transactions NOCHECK CONSTRAINT CK_RMS_Transactions_Dates;");
        Assert.Contains(disabledErrors, e => e.Contains("CK_RMS_Transactions_Dates on dbo.Transactions is disabled", StringComparison.Ordinal));

        var untrustedErrors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TABLE dbo.Transactions NOCHECK CONSTRAINT CK_RMS_Transactions_Dates;",
            "ALTER TABLE dbo.Transactions CHECK CONSTRAINT CK_RMS_Transactions_Dates;");
        Assert.Contains(untrustedErrors, e => e.Contains("CK_RMS_Transactions_Dates on dbo.Transactions is untrusted", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_Employees_Code_uniqueness()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "DROP INDEX IX_Employees_Code ON dbo.Employees;");
        Assert.Contains(errors, e => e.Contains("dbo.Employees(Code)", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_wrong_required_index_key_columns()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "DROP INDEX UX_AuthSessions_TokenHash ON dbo.AuthSessions;",
            "CREATE UNIQUE INDEX UX_AuthSessions_TokenHash ON dbo.AuthSessions (EmployeeId);");
        Assert.Contains(errors, e => e.Contains("Index UX_AuthSessions_TokenHash on dbo.AuthSessions key columns mismatch", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_default_constraint()
    {
        var errors = await VerifyAfterRolledBackMutationAsync("""
            DECLARE @df sysname;
            SELECT @df = d.name
            FROM sys.default_constraints d
            JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
            WHERE d.parent_object_id = OBJECT_ID(N'dbo.Transactions') AND c.name = N'CreationDate';
            DECLARE @dropSql nvarchar(max) = N'ALTER TABLE dbo.Transactions DROP CONSTRAINT ' + QUOTENAME(@df) + N';';
            EXEC sp_executesql @dropSql;
            """);
        Assert.Contains(errors, e => e.Contains("Missing default constraint on dbo.Transactions.CreationDate", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_wrong_sequence_definition()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "DROP SEQUENCE dbo.RMS_EmployeeIdSequence;",
            "CREATE SEQUENCE dbo.RMS_EmployeeIdSequence AS bigint START WITH 1 INCREMENT BY 2;");
        Assert.Contains(errors, e => e.Contains("Sequence dbo.RMS_EmployeeIdSequence definition mismatch", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_disabled_and_replaced_triggers()
    {
        var disabledErrors = await VerifyAfterRolledBackMutationAsync(
            "DISABLE TRIGGER dbo.trg_RMS_Transactions_NoOverlap ON dbo.Transactions;");
        Assert.Contains(disabledErrors, e => e.Contains("Trigger dbo.trg_RMS_Transactions_NoOverlap on dbo.Transactions is disabled", StringComparison.Ordinal));

        var replacedErrors = await VerifyAfterRolledBackMutationAsync(
            "ALTER TRIGGER dbo.trg_RMS_Transactions_NoOverlap ON dbo.Transactions AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; END;");
        Assert.Contains(replacedErrors, e => e.Contains("Trigger dbo.trg_RMS_Transactions_NoOverlap definition does not match", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_required_lookup_row()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "DELETE FROM dbo.TransactionTypes WHERE Id = 5;");
        Assert.Contains(errors, e => e.Contains("Missing lookup row dbo.TransactionTypes(Id=5", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_unexpected_view()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "CREATE VIEW dbo.v_UnexpectedReport AS SELECT Id FROM dbo.Employees;");
        Assert.Contains(errors, e => e.Contains("Unexpected view dbo.v_UnexpectedReport", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_unexpected_stored_procedure()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "CREATE PROCEDURE dbo.usp_UnexpectedProc AS BEGIN SET NOCOUNT ON; SELECT 1; END;");
        Assert.Contains(errors, e => e.Contains("Unexpected stored procedure dbo.usp_UnexpectedProc", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_unexpected_user_defined_type()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "CREATE TYPE dbo.UnexpectedCodeType FROM nvarchar(50) NOT NULL;");
        Assert.Contains(errors, e => e.Contains("Unexpected user-defined type dbo.UnexpectedCodeType", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_unexpected_database_level_trigger()
    {
        var errors = await VerifyAfterRolledBackMutationAsync(
            "CREATE TRIGGER trg_UnexpectedDbAudit ON DATABASE FOR CREATE_TABLE AS BEGIN SET NOCOUNT ON; END;");
        Assert.Contains(errors, e => e.Contains("Unexpected database-level trigger trg_UnexpectedDbAudit", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_additional_user_table()
    {
        var dboErrors = await VerifyAfterRolledBackMutationAsync(
            "CREATE TABLE dbo.UnexpectedExtraTable (Id int NOT NULL PRIMARY KEY);");
        Assert.Contains(dboErrors, e => e.Contains("Unexpected table dbo.UnexpectedExtraTable", StringComparison.Ordinal));

        var otherSchemaErrors = await VerifyAfterRolledBackMutationAsync(
            "CREATE SCHEMA audit;",
            "CREATE TABLE audit.ExternalAuditLog (Id int NOT NULL PRIMARY KEY);");
        Assert.Contains(otherSchemaErrors, e => e.Contains("Unexpected table audit.ExternalAuditLog", StringComparison.Ordinal));
    }

    [Trait("Category", "SchemaVerifier")]
    [Fact]
    public async Task Rejects_missing_converged_index_and_unapproved_stray_index()
    {
        var missingErrors = await VerifyAfterRolledBackMutationAsync(
            "DROP INDEX IX_Employees_ManagerId ON dbo.Employees;");
        Assert.Contains(missingErrors, e => e.Contains("Missing required index IX_Employees_ManagerId on dbo.Employees", StringComparison.Ordinal));

        var strayErrors = await VerifyAfterRolledBackMutationAsync(
            "CREATE NONCLUSTERED INDEX IX_RequestDecisionAudit_TransactionId1 ON dbo.RequestDecisionAudit (TransactionId);");
        Assert.Contains(strayErrors, e => e.Contains("Unexpected index IX_RequestDecisionAudit_TransactionId1 on dbo.RequestDecisionAudit", StringComparison.Ordinal));
    }
}
