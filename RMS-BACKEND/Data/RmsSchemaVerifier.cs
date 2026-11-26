using Microsoft.EntityFrameworkCore;

namespace RMS_BACKEND.Data;

/// <summary>Read-only compatibility gate used before an existing RMS database is baselined.</summary>
public static class RmsSchemaVerifier
{
    private static readonly string[] Tables = ["EmployeeLevels", "Statuses", "TransactionTypes", "Employees", "Transactions", "AuthSessions", "MedicalDocuments", "LoginAttempts", "RequestDecisionAudit"];
    private static readonly string[] Triggers = ["trg_RMS_Employees_DepartmentDomain", "trg_RMS_Employees_NoManagerCycle", "trg_RMS_Statuses_ReferencedDomain", "trg_RMS_Transactions_NoOverlap", "trg_RMS_Transactions_StatusDomain"];
    private static readonly string[] Sequences = ["RMS_EmployeeIdSequence", "RMS_TransactionIdSequence"];
    private static readonly string[] Indexes = ["UX_AuthSessions_TokenHash", "IX_AuthSessions_EmployeeId_ExpiresUtc", "IX_RMS_Transactions_Employee_Dates", "IX_RMS_Transactions_Status_Start", "IX_MedicalDocuments_TransactionId", "IX_RequestDecisionAudit_TransactionId"];

    public static async Task<IReadOnlyList<string>> VerifyAsync(ApplicationDbContext db)
    {
        var errors = new List<string>();
        await db.Database.OpenConnectionAsync();
        try
        {
            foreach (var table in Tables)
                if (!await ExistsAsync(db, "SELECT 1 FROM sys.tables WHERE schema_id=SCHEMA_ID(N'dbo') AND name=@name", table)) errors.Add($"Missing table dbo.{table}.");
            foreach (var trigger in Triggers)
                if (!await ExistsAsync(db, "SELECT 1 FROM sys.triggers WHERE parent_class=1 AND is_disabled=0 AND name=@name", trigger)) errors.Add($"Missing or disabled trigger dbo.{trigger}.");
            foreach (var sequence in Sequences)
                if (!await ExistsAsync(db, "SELECT 1 FROM sys.sequences WHERE schema_id=SCHEMA_ID(N'dbo') AND name=@name AND start_value=1 AND increment=1", sequence)) errors.Add($"Missing or incompatible sequence dbo.{sequence}.");
            foreach (var index in Indexes)
                if (!await ExistsAsync(db, "SELECT 1 FROM sys.indexes WHERE name=@name", index)) errors.Add($"Missing index {index}.");
            if (await ExistsAsync(db, "SELECT 1 FROM sys.computed_columns c JOIN sys.tables t ON t.object_id=c.object_id WHERE t.schema_id=SCHEMA_ID(N'dbo')", null)) errors.Add("Unexpected computed column exists in the RMS schema.");

            var defaults = new[] { ("Employees", "EmployeeRole"), ("Employees", "IsDeleted"), ("Transactions", "CreationDate") };
            foreach (var (table, column) in defaults)
                if (!await ExistsAsync(db, "SELECT 1 FROM sys.default_constraints d JOIN sys.columns c ON c.object_id=d.parent_object_id AND c.column_id=d.parent_column_id WHERE OBJECT_SCHEMA_NAME(d.parent_object_id)=N'dbo' AND OBJECT_NAME(d.parent_object_id)=@name AND c.name=@column", table, column)) errors.Add($"Missing default constraint dbo.{table}.{column}.");

            if (!await ExistsAsync(db, "SELECT 1 FROM sys.columns c JOIN sys.types t ON c.user_type_id=t.user_type_id WHERE c.object_id=OBJECT_ID(N'dbo.Transactions') AND c.name=N'ResponseMessage' AND t.name=N'nvarchar' AND c.max_length=2000", null)) errors.Add("Transactions.ResponseMessage must be nvarchar(1000).");
            if (!await ExistsAsync(db, "SELECT 1 FROM dbo.TransactionTypes WHERE Id=5 AND Sign=0", null)) errors.Add("Unpaid Leave must have neutral Sign=0.");
        }
        finally { await db.Database.CloseConnectionAsync(); }
        return errors;
    }

    private static async Task<bool> ExistsAsync(ApplicationDbContext db, string sql, string? name, string? column = null)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        if (name is not null) { var p = command.CreateParameter(); p.ParameterName = "@name"; p.Value = name; command.Parameters.Add(p); }
        if (column is not null) { var p = command.CreateParameter(); p.ParameterName = "@column"; p.Value = column; command.Parameters.Add(p); }
        return await command.ExecuteScalarAsync() is not null;
    }
}
