using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace RMS_BACKEND.Data;

/// <summary>
/// Read-only structural compatibility gate used before an existing RMS database is baselined.
/// Verifies tables, columns (type/length/precision/scale/nullability/identity), PKs, FKs,
/// check constraints, required indexes, Employees.Code uniqueness, defaults, sequences,
/// triggers (table/events/type/definition), required lookup seed rows, and rejects unexpected
/// user-defined database objects (extra tables, views, procedures, functions/synonyms, UDTs,
/// database-level triggers, extra sequences, and extra table triggers) without mutating data.
/// </summary>
public static partial class RmsSchemaVerifier
{
    private sealed record ColumnSpec(
        string Table, string Column, string SqlType, short MaxLength, byte Precision, byte Scale,
        bool IsNullable, bool IsIdentity = false);

    private sealed record ForeignKeySpec(
        string Table, string Column, string RefTable, string RefColumn, string DeleteAction = "NO_ACTION");

    private sealed record CheckSpec(string Table, string Name, string NormalizedDefinition);

    private sealed record IndexSpec(
        string Table, string Name, bool IsUnique, string KeyColumns, string IncludedColumns, string? FilterDefinition = null);

    private sealed record DefaultSpec(string Table, string Column, params string[] AcceptedDefinitions);

    private sealed record SequenceSpec(string Name, string SqlType, long StartValue, long Increment);

    private sealed record TriggerSpec(
        string Table, string Name, string Events, bool IsInsteadOf, string ExpectedSql);

    private static readonly string[] ExpectedTables =
    [
        "AuthSessions", "EmployeeLevels", "Employees", "LoginAttempts",
        "MedicalDocuments", "RequestDecisionAudit", "Statuses", "Transactions", "TransactionTypes"
    ];

    private static readonly ColumnSpec[] ExpectedColumns =
    [
        // AuthSessions (6)
        new("AuthSessions", "Id", "uniqueidentifier", 16, 0, 0, false),
        new("AuthSessions", "TokenHash", "varbinary", 32, 0, 0, false),
        new("AuthSessions", "EmployeeId", "int", 4, 10, 0, false),
        new("AuthSessions", "CreatedUtc", "datetime2", 8, 27, 7, false),
        new("AuthSessions", "ExpiresUtc", "datetime2", 8, 27, 7, false),
        new("AuthSessions", "RevokedUtc", "datetime2", 8, 27, 7, true),
        // EmployeeLevels (3)
        new("EmployeeLevels", "Id", "int", 4, 10, 0, false),
        new("EmployeeLevels", "LevelName", "nvarchar", 100, 0, 0, false),
        new("EmployeeLevels", "AnnualLeaveEntitlement", "int", 4, 10, 0, false),
        // Employees (10)
        new("Employees", "Id", "int", 4, 10, 0, false),
        new("Employees", "Code", "nvarchar", 100, 0, 0, false),
        new("Employees", "Name", "nvarchar", 400, 0, 0, false),
        new("Employees", "Password", "nvarchar", 400, 0, 0, false),
        new("Employees", "DepartmentID", "int", 4, 10, 0, false),
        new("Employees", "EmployeeLevelId", "int", 4, 10, 0, false),
        new("Employees", "ManagerId", "int", 4, 10, 0, true),
        new("Employees", "EmployeeRole", "int", 4, 10, 0, false),
        new("Employees", "DateOfEmployment", "datetime2", 8, 27, 7, false),
        new("Employees", "IsDeleted", "bit", 1, 1, 0, false),
        // LoginAttempts (3)
        new("LoginAttempts", "AccountHash", "varbinary", 32, 0, 0, false),
        new("LoginAttempts", "WindowStartUtc", "datetime2", 8, 27, 7, false),
        new("LoginAttempts", "AttemptCount", "int", 4, 10, 0, false),
        // MedicalDocuments (9)
        new("MedicalDocuments", "Id", "uniqueidentifier", 16, 0, 0, false),
        new("MedicalDocuments", "TransactionId", "int", 4, 10, 0, false),
        new("MedicalDocuments", "UploadedByEmployeeId", "int", 4, 10, 0, false),
        new("MedicalDocuments", "OriginalName", "nvarchar", 510, 0, 0, false),
        new("MedicalDocuments", "MimeType", "nvarchar", 200, 0, 0, false),
        new("MedicalDocuments", "SizeBytes", "int", 4, 10, 0, false),
        new("MedicalDocuments", "Sha256", "varbinary", 32, 0, 0, false),
        new("MedicalDocuments", "Content", "varbinary", -1, 0, 0, false),
        new("MedicalDocuments", "UploadedUtc", "datetime2", 8, 27, 7, false),
        // RequestDecisionAudit (8)
        new("RequestDecisionAudit", "Id", "uniqueidentifier", 16, 0, 0, false),
        new("RequestDecisionAudit", "TransactionId", "int", 4, 10, 0, false),
        new("RequestDecisionAudit", "ActorEmployeeId", "int", 4, 10, 0, false),
        new("RequestDecisionAudit", "Action", "nvarchar", 32, 0, 0, false),
        new("RequestDecisionAudit", "FromStatusId", "int", 4, 10, 0, false),
        new("RequestDecisionAudit", "ToStatusId", "int", 4, 10, 0, false),
        new("RequestDecisionAudit", "OccurredUtc", "datetime2", 8, 27, 7, false),
        new("RequestDecisionAudit", "ResponseMessage", "nvarchar", 2000, 0, 0, true),
        // Statuses (3)
        new("Statuses", "Id", "int", 4, 10, 0, false, IsIdentity: true),
        new("Statuses", "StatusName", "nvarchar", 200, 0, 0, false),
        new("Statuses", "StatusType", "nvarchar", 100, 0, 0, false),
        // Transactions (11)
        new("Transactions", "Id", "int", 4, 10, 0, false),
        new("Transactions", "EmployeeId", "int", 4, 10, 0, false),
        new("Transactions", "TransactionTypesID", "int", 4, 10, 0, false),
        new("Transactions", "StartDate", "datetime2", 8, 27, 7, false),
        new("Transactions", "EndDate", "datetime2", 8, 27, 7, false),
        new("Transactions", "SubstituteEmployeeId", "int", 4, 10, 0, true),
        new("Transactions", "LeaveRationale", "nvarchar", 1000, 0, 0, true),
        new("Transactions", "StatusID", "int", 4, 10, 0, false),
        new("Transactions", "ResponseMessage", "nvarchar", 2000, 0, 0, true),
        new("Transactions", "CreationDate", "datetime2", 8, 27, 7, false),
        new("Transactions", "ResponseDate", "datetime2", 8, 27, 7, true),
        // TransactionTypes (4)
        new("TransactionTypes", "Id", "int", 4, 10, 0, false),
        new("TransactionTypes", "TransactionTypeName", "nvarchar", 200, 0, 0, false),
        new("TransactionTypes", "Unit", "decimal", 5, 5, 2, false),
        new("TransactionTypes", "Sign", "int", 4, 10, 0, false)
    ];

    private static readonly (string Table, string KeyColumns)[] ExpectedPrimaryKeys =
    [
        ("AuthSessions", "Id"),
        ("EmployeeLevels", "Id"),
        ("Employees", "Id"),
        ("LoginAttempts", "AccountHash"),
        ("MedicalDocuments", "Id"),
        ("RequestDecisionAudit", "Id"),
        ("Statuses", "Id"),
        ("Transactions", "Id"),
        ("TransactionTypes", "Id")
    ];

    private static readonly ForeignKeySpec[] ExpectedForeignKeys =
    [
        new("AuthSessions", "EmployeeId", "Employees", "Id"),
        new("Employees", "DepartmentID", "Statuses", "Id"),
        new("Employees", "EmployeeLevelId", "EmployeeLevels", "Id"),
        new("Employees", "ManagerId", "Employees", "Id"),
        new("MedicalDocuments", "TransactionId", "Transactions", "Id"),
        new("MedicalDocuments", "UploadedByEmployeeId", "Employees", "Id"),
        new("RequestDecisionAudit", "ActorEmployeeId", "Employees", "Id"),
        new("RequestDecisionAudit", "TransactionId", "Transactions", "Id"),
        new("Transactions", "EmployeeId", "Employees", "Id"),
        new("Transactions", "StatusID", "Statuses", "Id"),
        new("Transactions", "SubstituteEmployeeId", "Employees", "Id"),
        new("Transactions", "TransactionTypesID", "TransactionTypes", "Id")
    ];

    private static readonly CheckSpec[] ExpectedChecks =
    [
        new("AuthSessions", "CK_AuthSessions_Expiry", "([ExpiresUtc]>[CreatedUtc])"),
        new("Employees", "CK_RMS_Employees_EmploymentDate", "([DateOfEmployment]<=CONVERT([date],getdate()))"),
        new("Employees", "CK_RMS_Employees_ManagerNotSelf", "([ManagerId] IS NULL OR [ManagerId]<>[Id])"),
        new("Employees", "CK_RMS_Employees_PasswordNotEmpty", "(len(ltrim(rtrim([Password])))>(0))"),
        new("Employees", "CK_RMS_Employees_Role", "([EmployeeRole]=(1) OR [EmployeeRole]=(0))"),
        new("LoginAttempts", "CK_LoginAttempts_Count", "([AttemptCount]>=(0) AND [AttemptCount]<=(6))"),
        new("MedicalDocuments", "CK_MedicalDocuments_ContentSize", "(datalength([Content])=[SizeBytes])"),
        new("MedicalDocuments", "CK_MedicalDocuments_Size", "([SizeBytes]>(0) AND [SizeBytes]<=(10485760))"),
        new("RequestDecisionAudit", "CK_RequestDecisionAudit_Action", "([Action]=N'Reject' OR [Action]=N'Approve')"),
        new("RequestDecisionAudit", "CK_RequestDecisionAudit_Transition", "([FromStatusId]<>[ToStatusId])"),
        new("Transactions", "CK_RMS_Transactions_Dates", "([EndDate]>=[StartDate])"),
        new("TransactionTypes", "CK_RMS_TransactionTypes_Sign", "([Sign]=(1) OR [Sign]=(0) OR [Sign]=(-1))"),
        new("TransactionTypes", "CK_RMS_TransactionTypes_Unit", "([Unit]>(0))")
    ];

    private static readonly IndexSpec[] ExpectedRequiredIndexes =
    [
        new("AuthSessions", "UX_AuthSessions_TokenHash", true, "TokenHash", ""),
        new("AuthSessions", "IX_AuthSessions_EmployeeId_ExpiresUtc", false, "EmployeeId,ExpiresUtc", ""),
        new("MedicalDocuments", "IX_MedicalDocuments_TransactionId", false, "TransactionId", ""),
        new("RequestDecisionAudit", "IX_RequestDecisionAudit_TransactionId", false, "TransactionId,OccurredUtc", ""),
        new("Transactions", "IX_RMS_Transactions_Employee_Dates", false, "EmployeeId,StartDate,EndDate", "StatusID"),
        new("Transactions", "IX_RMS_Transactions_Status_Start", false, "StatusID,StartDate", "EmployeeId,EndDate")
    ];

    private static readonly IndexSpec[] ExpectedConvergenceIndexes =
    [
        new("Employees", "IX_Employees_DepartmentID", false, "DepartmentID", ""),
        new("Employees", "IX_Employees_ManagerId", false, "ManagerId", "")
    ];

    private static readonly DefaultSpec[] ExpectedDefaults =
    [
        new("Employees", "EmployeeRole", "((0))"),
        new("Employees", "IsDeleted", "((0))", "(CONVERT([bit],(0)))"),
        new("Transactions", "CreationDate", "(getdate())")
    ];

    private static readonly SequenceSpec[] ExpectedSequences =
    [
        new("RMS_EmployeeIdSequence", "int", 1, 1),
        new("RMS_TransactionIdSequence", "int", 1, 1)
    ];

    private static readonly TriggerSpec[] ExpectedTriggers =
    [
        new("Employees", "trg_RMS_Employees_DepartmentDomain", "INSERT,UPDATE", false,
            "CREATE TRIGGER dbo.trg_RMS_Employees_DepartmentDomain ON dbo.Employees AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Statuses s ON s.Id=i.DepartmentID WHERE s.StatusType <> N'Department') THROW 51017, 'DepartmentID must reference a Department status.', 1; END;"),
        new("Employees", "trg_RMS_Employees_NoManagerCycle", "INSERT,UPDATE", false,
            "CREATE TRIGGER dbo.trg_RMS_Employees_NoManagerCycle ON dbo.Employees AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; DECLARE @invalid bit=0; WITH chain AS (SELECT Id AS RootId, ManagerId, 0 AS Depth FROM inserted WHERE ManagerId IS NOT NULL UNION ALL SELECT c.RootId, e.ManagerId, c.Depth+1 FROM chain c JOIN dbo.Employees e ON e.Id=c.ManagerId WHERE c.ManagerId<>c.RootId AND c.Depth<100) SELECT @invalid=1 FROM chain WHERE ManagerId=RootId OR Depth=100 OPTION (MAXRECURSION 100); IF @invalid=1 THROW 51093, 'Manager hierarchy cannot contain a cycle or exceed 100 levels.', 1; END;"),
        new("Statuses", "trg_RMS_Statuses_ReferencedDomain", "UPDATE", false,
            "CREATE TRIGGER dbo.trg_RMS_Statuses_ReferencedDomain ON dbo.Statuses AFTER UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Employees e ON e.DepartmentID=i.Id WHERE i.StatusType <> N'Department') OR EXISTS(SELECT 1 FROM inserted i JOIN dbo.Transactions t ON t.StatusID=i.Id WHERE i.StatusType <> N'TransactionStatus') THROW 51019, 'Referenced status cannot change to a conflicting domain.', 1; END;"),
        new("Transactions", "trg_RMS_Transactions_NoOverlap", "INSERT,UPDATE", false,
            "CREATE TRIGGER dbo.trg_RMS_Transactions_NoOverlap ON dbo.Transactions AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Transactions t WITH (UPDLOCK,HOLDLOCK,INDEX(IX_RMS_Transactions_Employee_Dates)) ON t.EmployeeId=i.EmployeeId AND t.Id<>i.Id WHERE i.StatusID IN (1,2,3) AND t.StatusID IN (1,2,3) AND t.StartDate < DATEADD(day,1,CAST(i.EndDate AS date)) AND i.StartDate < DATEADD(day,1,CAST(t.EndDate AS date))) THROW 51043, 'Active leave requests may not overlap for one employee.', 1; END;"),
        new("Transactions", "trg_RMS_Transactions_StatusDomain", "INSERT,UPDATE", false,
            "CREATE TRIGGER dbo.trg_RMS_Transactions_StatusDomain ON dbo.Transactions AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Statuses s ON s.Id=i.StatusID WHERE s.StatusType <> N'TransactionStatus') THROW 51018, 'StatusID must reference a TransactionStatus.', 1; END;")
    ];

    private static readonly (int Id, string Name, int Entitlement)[] ExpectedEmployeeLevels =
    [
        (1, "A", 15),
        (2, "B", 24)
    ];

    private static readonly (int Id, string Name, string Type)[] ExpectedStatuses =
    [
        (1, "Pending", "TransactionStatus"),
        (2, "Pending HR", "TransactionStatus"),
        (3, "Approved by HR", "TransactionStatus"),
        (4, "Rejected by Manager", "TransactionStatus"),
        (5, "Rejected by HR", "TransactionStatus"),
        (6, "Cancelled by Employee", "TransactionStatus"),
        (7, "Quality", "Department"),
        (8, "Production", "Department"),
        (9, "IT", "Department"),
        (10, "HR", "Department"),
        (11, "Board", "Department")
    ];

    private static readonly (int Id, string Name, decimal Unit, int Sign)[] ExpectedTransactionTypes =
    [
        (1, "Sick Leave", 1.00m, 0),
        (2, "Annual Leave", 1.00m, -1),
        (3, "Half Day", 0.50m, -1),
        (4, "Bonus Leave", 1.00m, 1),
        (5, "Unpaid Leave", 1.00m, 0)
    ];

    /// <summary>Verifies the full converged RMS target schema (including post-convergence indexes and rejecting unapproved indexes).</summary>
    public static Task<IReadOnlyList<string>> VerifyAsync(ApplicationDbContext db) =>
        VerifyInternalAsync(db, requireConvergedIndexes: true);

    /// <summary>Explicit alias for full converged RMS target schema verification.</summary>
    public static Task<IReadOnlyList<string>> VerifyConvergedAsync(ApplicationDbContext db) =>
        VerifyInternalAsync(db, requireConvergedIndexes: true);

    /// <summary>Verifies the pre-convergence legacy RMS baseline before recording the initial migration history row.</summary>
    public static Task<IReadOnlyList<string>> VerifyBaselineAsync(ApplicationDbContext db) =>
        VerifyInternalAsync(db, requireConvergedIndexes: false);

    private static async Task<IReadOnlyList<string>> VerifyInternalAsync(ApplicationDbContext db, bool requireConvergedIndexes)
    {
        var errors = new List<string>();
        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        var currentTx = db.Database.CurrentTransaction?.GetDbTransaction();
        if (shouldClose) await db.Database.OpenConnectionAsync();
        try
        {
            DbCommand CreateCmd(string sql)
            {
                var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Transaction = currentTx;
                return cmd;
            }

            // 1. Tables
            var actualTables = await LoadTablesAsync(CreateCmd);
            foreach (var table in ExpectedTables)
                if (!actualTables.Contains(table))
                    errors.Add($"Missing table dbo.{table}.");

            // 2. Columns (SQL type, max_length, precision, scale, nullability, identity)
            var actualColumns = await LoadColumnsAsync(CreateCmd);
            var expectedColKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var spec in ExpectedColumns)
            {
                var key = $"{spec.Table}.{spec.Column}";
                expectedColKeys.Add(key);
                if (!actualTables.Contains(spec.Table)) continue;
                if (!actualColumns.TryGetValue(key, out var col))
                {
                    errors.Add($"Missing column dbo.{spec.Table}.{spec.Column}.");
                    continue;
                }
                if (!string.Equals(col.SqlType, spec.SqlType, StringComparison.OrdinalIgnoreCase)
                    || col.MaxLength != spec.MaxLength
                    || col.Precision != spec.Precision
                    || col.Scale != spec.Scale)
                {
                    errors.Add($"Column dbo.{spec.Table}.{spec.Column} type mismatch: expected {spec.SqlType}(len={spec.MaxLength},p={spec.Precision},s={spec.Scale}), found {col.SqlType}(len={col.MaxLength},p={col.Precision},s={col.Scale}).");
                }
                if (col.IsNullable != spec.IsNullable)
                    errors.Add($"Column dbo.{spec.Table}.{spec.Column} nullability mismatch: expected {(spec.IsNullable ? "NULL" : "NOT NULL")}, found {(col.IsNullable ? "NULL" : "NOT NULL")}.");
                if (col.IsIdentity != spec.IsIdentity)
                    errors.Add($"Column dbo.{spec.Table}.{spec.Column} identity mismatch: expected {spec.IsIdentity}, found {col.IsIdentity}.");
            }
            foreach (var actualKey in actualColumns.Keys)
            {
                var tableName = actualKey.Split('.')[0];
                if (ExpectedTables.Contains(tableName, StringComparer.OrdinalIgnoreCase) && !expectedColKeys.Contains(actualKey))
                    errors.Add($"Unexpected column dbo.{actualKey}.");
            }

            // 3. Primary Keys
            var actualPks = await LoadPrimaryKeysAsync(CreateCmd);
            foreach (var (table, expectedKeys) in ExpectedPrimaryKeys)
            {
                if (!actualTables.Contains(table)) continue;
                if (!actualPks.TryGetValue(table, out var actualKeys))
                    errors.Add($"Missing primary key on dbo.{table}({expectedKeys}).");
                else if (!string.Equals(actualKeys, expectedKeys, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Primary key mismatch on dbo.{table}: expected ({expectedKeys}), found ({actualKeys}).");
            }

            // 4. Foreign Keys (structural match preserving legacy vs EF naming)
            var actualFks = await LoadForeignKeysAsync(CreateCmd);
            foreach (var spec in ExpectedForeignKeys)
            {
                if (!actualTables.Contains(spec.Table)) continue;
                var match = actualFks.FirstOrDefault(f =>
                    string.Equals(f.Table, spec.Table, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.Column, spec.Column, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.RefTable, spec.RefTable, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(f.RefColumn, spec.RefColumn, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    errors.Add($"Missing foreign key dbo.{spec.Table}.{spec.Column} -> dbo.{spec.RefTable}.{spec.RefColumn}.");
                    continue;
                }
                if (!string.Equals(match.DeleteAction, spec.DeleteAction, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Foreign key dbo.{spec.Table}.{spec.Column} delete action mismatch: expected {spec.DeleteAction}, found {match.DeleteAction}.");
                if (match.IsDisabled)
                    errors.Add($"Foreign key {match.Name} on dbo.{spec.Table}.{spec.Column} is disabled.");
            }

            // 5. Check Constraints (existence, enabled, trusted, normalized definition)
            var actualChecks = await LoadCheckConstraintsAsync(CreateCmd);
            foreach (var spec in ExpectedChecks)
            {
                if (!actualTables.Contains(spec.Table)) continue;
                var key = $"{spec.Table}.{spec.Name}";
                if (!actualChecks.TryGetValue(key, out var check))
                {
                    errors.Add($"Missing check constraint {spec.Name} on dbo.{spec.Table}.");
                    continue;
                }
                if (check.IsDisabled)
                    errors.Add($"Check constraint {spec.Name} on dbo.{spec.Table} is disabled.");
                if (check.IsNotTrusted)
                    errors.Add($"Check constraint {spec.Name} on dbo.{spec.Table} is untrusted.");
                if (!string.Equals(NormalizeSql(check.Definition), NormalizeSql(spec.NormalizedDefinition), StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Check constraint {spec.Name} on dbo.{spec.Table} definition mismatch: expected '{spec.NormalizedDefinition}', found '{check.Definition}'.");
            }

            // 6. Required & Converged Indexes, Unapproved Index Guard, & 7. Employees.Code Uniqueness
            var actualIndexes = await LoadIndexesAsync(CreateCmd);
            var approvedIndexSpecs = ExpectedRequiredIndexes.Concat(ExpectedConvergenceIndexes).ToArray();
            foreach (var spec in approvedIndexSpecs)
            {
                if (!actualTables.Contains(spec.Table)) continue;
                var isBaselineRequired = ExpectedRequiredIndexes.Contains(spec);
                var idx = actualIndexes.FirstOrDefault(i =>
                    string.Equals(i.Table, spec.Table, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(i.Name, spec.Name, StringComparison.OrdinalIgnoreCase));
                if (idx is null)
                {
                    if (isBaselineRequired || requireConvergedIndexes)
                        errors.Add($"Missing required index {spec.Name} on dbo.{spec.Table}.");
                    continue;
                }
                if (idx.IsUnique != spec.IsUnique)
                    errors.Add($"Index {spec.Name} on dbo.{spec.Table} uniqueness mismatch: expected {spec.IsUnique}, found {idx.IsUnique}.");
                if (!string.Equals(idx.KeyColumns, spec.KeyColumns, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Index {spec.Name} on dbo.{spec.Table} key columns mismatch: expected ({spec.KeyColumns}), found ({idx.KeyColumns}).");
                if (!string.Equals(idx.IncludedColumns, spec.IncludedColumns, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Index {spec.Name} on dbo.{spec.Table} included columns mismatch: expected ({spec.IncludedColumns}), found ({idx.IncludedColumns}).");
                if (!string.Equals(idx.FilterDefinition ?? "", spec.FilterDefinition ?? "", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Index {spec.Name} on dbo.{spec.Table} filter mismatch: expected '{spec.FilterDefinition ?? ""}', found '{idx.FilterDefinition ?? ""}'.");
            }

            foreach (var idx in actualIndexes)
            {
                if (!ExpectedTables.Contains(idx.Table, StringComparer.OrdinalIgnoreCase) || idx.IsPrimaryKey)
                    continue;
                var isEmployeesCodeUnique = string.Equals(idx.Table, "Employees", StringComparison.OrdinalIgnoreCase)
                    && idx.IsUnique
                    && string.IsNullOrEmpty(idx.FilterDefinition)
                    && string.Equals(idx.KeyColumns, "Code", StringComparison.OrdinalIgnoreCase);
                if (isEmployeesCodeUnique) continue;
                var isApproved = approvedIndexSpecs.Any(s =>
                    string.Equals(s.Table, idx.Table, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Name, idx.Name, StringComparison.OrdinalIgnoreCase));
                if (!isApproved)
                    errors.Add($"Unexpected index {idx.Name} on dbo.{idx.Table}.");
            }

            if (actualTables.Contains("Employees"))
            {
                var hasUniqueCode = actualIndexes.Any(i =>
                    string.Equals(i.Table, "Employees", StringComparison.OrdinalIgnoreCase) &&
                    i.IsUnique &&
                    !i.IsPrimaryKey &&
                    string.IsNullOrEmpty(i.FilterDefinition) &&
                    string.Equals(i.KeyColumns, "Code", StringComparison.OrdinalIgnoreCase));
                if (!hasUniqueCode)
                    errors.Add("Missing unfiltered uniqueness enforcement (unique constraint or unique index) on dbo.Employees(Code).");
            }

            // 8. Defaults (existence and expression)
            var actualDefaults = await LoadDefaultsAsync(CreateCmd);
            foreach (var spec in ExpectedDefaults)
            {
                if (!actualTables.Contains(spec.Table)) continue;
                var key = $"{spec.Table}.{spec.Column}";
                if (!actualDefaults.TryGetValue(key, out var defExpr))
                    errors.Add($"Missing default constraint on dbo.{spec.Table}.{spec.Column}.");
                else if (!spec.AcceptedDefinitions.Any(expected =>
                    string.Equals(NormalizeSql(defExpr), NormalizeSql(expected), StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"Default constraint mismatch on dbo.{spec.Table}.{spec.Column}: expected one of [{string.Join(", ", spec.AcceptedDefinitions)}], found '{defExpr}'.");
            }

            // Computed columns guard
            if (await ExistsAsync(CreateCmd, "SELECT 1 FROM sys.computed_columns c JOIN sys.tables t ON t.object_id=c.object_id WHERE t.schema_id=SCHEMA_ID(N'dbo')"))
                errors.Add("Unexpected computed column exists in the RMS schema.");

            // 9. Sequences (type, start_value, increment)
            var actualSequences = await LoadSequencesAsync(CreateCmd);
            foreach (var spec in ExpectedSequences)
            {
                if (!actualSequences.TryGetValue(spec.Name, out var seq))
                {
                    errors.Add($"Missing sequence dbo.{spec.Name}.");
                    continue;
                }
                if (!string.Equals(seq.SqlType, spec.SqlType, StringComparison.OrdinalIgnoreCase)
                    || seq.StartValue != spec.StartValue
                    || seq.Increment != spec.Increment)
                {
                    errors.Add($"Sequence dbo.{spec.Name} definition mismatch: expected {spec.SqlType}(start={spec.StartValue},inc={spec.Increment}), found {seq.SqlType}(start={seq.StartValue},inc={seq.Increment}).");
                }
            }

            // 10. Triggers (parent table, enabled, AFTER, events, normalized SQL definition)
            var actualTriggers = await LoadTriggersAsync(CreateCmd);
            foreach (var spec in ExpectedTriggers)
            {
                if (!actualTables.Contains(spec.Table)) continue;
                if (!actualTriggers.TryGetValue(spec.Name, out var tr))
                {
                    errors.Add($"Missing trigger dbo.{spec.Name} on dbo.{spec.Table}.");
                    continue;
                }
                if (!string.Equals(tr.Table, spec.Table, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Trigger dbo.{spec.Name} attached to wrong table: expected dbo.{spec.Table}, found dbo.{tr.Table}.");
                if (tr.IsDisabled)
                    errors.Add($"Trigger dbo.{spec.Name} on dbo.{spec.Table} is disabled.");
                if (tr.IsInsteadOf != spec.IsInsteadOf)
                    errors.Add($"Trigger dbo.{spec.Name} type mismatch: expected {(spec.IsInsteadOf ? "INSTEAD OF" : "AFTER")}, found {(tr.IsInsteadOf ? "INSTEAD OF" : "AFTER")}.");
                if (!string.Equals(tr.Events, spec.Events, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Trigger dbo.{spec.Name} events mismatch: expected ({spec.Events}), found ({tr.Events}).");
                if (!string.Equals(NormalizeTriggerSql(tr.Definition), NormalizeTriggerSql(spec.ExpectedSql), StringComparison.OrdinalIgnoreCase))
                    errors.Add($"Trigger dbo.{spec.Name} definition does not match the expected RMS baseline trigger.");
            }

            // 11. Required Lookup Seed Data (only queried when table and required columns exist)
            await VerifyLookupDataAsync(CreateCmd, actualTables, actualColumns, errors);

            // 12. Reject unexpected user-defined database objects across all schemas
            await VerifyUnexpectedObjectsAsync(CreateCmd, errors);
        }
        finally
        {
            if (shouldClose) await db.Database.CloseConnectionAsync();
        }
        return errors;
    }

    private static async Task VerifyUnexpectedObjectsAsync(Func<string, DbCommand> createCmd, List<string> errors)
    {
        var expectedTables = new HashSet<string>(ExpectedTables, StringComparer.OrdinalIgnoreCase);
        var expectedSequences = new HashSet<string>(ExpectedSequences.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        var expectedTriggers = new HashSet<string>(ExpectedTriggers.Select(t => t.Name), StringComparer.OrdinalIgnoreCase);

        // Additional user tables in dbo or any non-dbo schema (except EF's dbo.__EFMigrationsHistory)
        await using (var cmd = createCmd("SELECT SCHEMA_NAME(schema_id), name FROM sys.tables WHERE is_ms_shipped = 0 ORDER BY SCHEMA_NAME(schema_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var schema = reader.GetString(0);
                var name = reader.GetString(1);
                var isExpectedDbo = string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase)
                    && (expectedTables.Contains(name) || string.Equals(name, "__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase));
                if (!isExpectedDbo)
                    errors.Add($"Unexpected table {schema}.{name}.");
            }
        }

        // Unexpected views
        await using (var cmd = createCmd("SELECT SCHEMA_NAME(schema_id), name FROM sys.views WHERE is_ms_shipped = 0 ORDER BY SCHEMA_NAME(schema_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                errors.Add($"Unexpected view {reader.GetString(0)}.{reader.GetString(1)}.");
        }

        // Unexpected stored procedures
        await using (var cmd = createCmd("SELECT SCHEMA_NAME(schema_id), name FROM sys.procedures WHERE is_ms_shipped = 0 ORDER BY SCHEMA_NAME(schema_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                errors.Add($"Unexpected stored procedure {reader.GetString(0)}.{reader.GetString(1)}.");
        }

        // Unexpected user functions and synonyms
        await using (var cmd = createCmd("SELECT SCHEMA_NAME(schema_id), name, type_desc FROM sys.objects WHERE is_ms_shipped = 0 AND type IN ('FN', 'IF', 'TF', 'SN') ORDER BY SCHEMA_NAME(schema_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                errors.Add($"Unexpected database object ({reader.GetString(2)}) {reader.GetString(0)}.{reader.GetString(1)}.");
        }

        // Unexpected user-defined types (alias and table types)
        await using (var cmd = createCmd("SELECT SCHEMA_NAME(schema_id), name FROM sys.types WHERE is_user_defined = 1 ORDER BY SCHEMA_NAME(schema_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                errors.Add($"Unexpected user-defined type {reader.GetString(0)}.{reader.GetString(1)}.");
        }

        // Unexpected database-level DDL triggers
        await using (var cmd = createCmd("SELECT name FROM sys.triggers WHERE parent_class = 0 AND is_ms_shipped = 0 ORDER BY name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                errors.Add($"Unexpected database-level trigger {reader.GetString(0)}.");
        }

        // Unexpected sequences
        await using (var cmd = createCmd("SELECT SCHEMA_NAME(schema_id), name FROM sys.sequences WHERE is_ms_shipped = 0 ORDER BY SCHEMA_NAME(schema_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var schema = reader.GetString(0);
                var name = reader.GetString(1);
                if (!string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase) || !expectedSequences.Contains(name))
                    errors.Add($"Unexpected sequence {schema}.{name}.");
            }
        }

        // Unexpected table-level triggers
        await using (var cmd = createCmd("SELECT OBJECT_SCHEMA_NAME(parent_id), OBJECT_NAME(parent_id), name FROM sys.triggers WHERE parent_class = 1 AND is_ms_shipped = 0 ORDER BY OBJECT_SCHEMA_NAME(parent_id), OBJECT_NAME(parent_id), name;"))
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                var schema = reader.GetString(0);
                var table = reader.GetString(1);
                var name = reader.GetString(2);
                if (!string.Equals(schema, "dbo", StringComparison.OrdinalIgnoreCase) || !expectedTriggers.Contains(name))
                    errors.Add($"Unexpected table trigger {schema}.{name} on {schema}.{table}.");
            }
        }
    }

    private static async Task VerifyLookupDataAsync(
        Func<string, DbCommand> createCmd,
        HashSet<string> actualTables,
        Dictionary<string, ColumnRow> actualColumns,
        List<string> errors)
    {
        if (actualTables.Contains("EmployeeLevels")
            && actualColumns.ContainsKey("EmployeeLevels.Id")
            && actualColumns.ContainsKey("EmployeeLevels.LevelName")
            && actualColumns.ContainsKey("EmployeeLevels.AnnualLeaveEntitlement"))
        {
            var levels = new Dictionary<int, (string Name, int Entitlement)>();
            await using var cmd = createCmd("SELECT Id, LevelName, AnnualLeaveEntitlement FROM dbo.EmployeeLevels;");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                levels[reader.GetInt32(0)] = (reader.GetString(1), reader.GetInt32(2));

            foreach (var (id, name, entitlement) in ExpectedEmployeeLevels)
            {
                if (!levels.TryGetValue(id, out var actual))
                    errors.Add($"Missing lookup row dbo.EmployeeLevels(Id={id}, LevelName='{name}').");
                else if (!string.Equals(actual.Name, name, StringComparison.Ordinal) || actual.Entitlement != entitlement)
                    errors.Add($"Lookup mismatch dbo.EmployeeLevels(Id={id}): expected ('{name}', {entitlement}), found ('{actual.Name}', {actual.Entitlement}).");
            }
        }

        if (actualTables.Contains("Statuses")
            && actualColumns.ContainsKey("Statuses.Id")
            && actualColumns.ContainsKey("Statuses.StatusName")
            && actualColumns.ContainsKey("Statuses.StatusType"))
        {
            var statuses = new Dictionary<int, (string Name, string Type)>();
            await using var cmd = createCmd("SELECT Id, StatusName, StatusType FROM dbo.Statuses;");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                statuses[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));

            foreach (var (id, name, type) in ExpectedStatuses)
            {
                if (!statuses.TryGetValue(id, out var actual))
                    errors.Add($"Missing lookup row dbo.Statuses(Id={id}, StatusName='{name}', StatusType='{type}').");
                else if (!string.Equals(actual.Name, name, StringComparison.Ordinal) || !string.Equals(actual.Type, type, StringComparison.Ordinal))
                    errors.Add($"Lookup mismatch dbo.Statuses(Id={id}): expected ('{name}', '{type}'), found ('{actual.Name}', '{actual.Type}').");
            }
        }

        if (actualTables.Contains("TransactionTypes")
            && actualColumns.ContainsKey("TransactionTypes.Id")
            && actualColumns.ContainsKey("TransactionTypes.TransactionTypeName")
            && actualColumns.ContainsKey("TransactionTypes.Unit")
            && actualColumns.ContainsKey("TransactionTypes.Sign"))
        {
            var types = new Dictionary<int, (string Name, decimal Unit, int Sign)>();
            await using var cmd = createCmd("SELECT Id, TransactionTypeName, Unit, Sign FROM dbo.TransactionTypes;");
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                types[reader.GetInt32(0)] = (reader.GetString(1), Convert.ToDecimal(reader.GetValue(2)), Convert.ToInt32(reader.GetValue(3)));

            foreach (var (id, name, unit, sign) in ExpectedTransactionTypes)
            {
                if (!types.TryGetValue(id, out var actual))
                    errors.Add($"Missing lookup row dbo.TransactionTypes(Id={id}, Name='{name}').");
                else if (!string.Equals(actual.Name, name, StringComparison.Ordinal) || actual.Unit != unit || actual.Sign != sign)
                    errors.Add($"Lookup mismatch dbo.TransactionTypes(Id={id}): expected ('{name}', Unit={unit}, Sign={sign}), found ('{actual.Name}', Unit={actual.Unit}, Sign={actual.Sign}).");
            }
        }
    }

    private sealed record ColumnRow(string SqlType, short MaxLength, byte Precision, byte Scale, bool IsNullable, bool IsIdentity);
    private sealed record ForeignKeyRow(string Name, string Table, string Column, string RefTable, string RefColumn, string DeleteAction, bool IsDisabled);
    private sealed record CheckRow(bool IsDisabled, bool IsNotTrusted, string Definition);
    private sealed record IndexRow(string Table, string Name, bool IsPrimaryKey, bool IsUnique, string KeyColumns, string IncludedColumns, string? FilterDefinition);
    private sealed record SequenceRow(string SqlType, long StartValue, long Increment);
    private sealed record TriggerRow(string Table, bool IsDisabled, bool IsInsteadOf, string Events, string Definition);

    private static async Task<HashSet<string>> LoadTablesAsync(Func<string, DbCommand> createCmd)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("SELECT name FROM sys.tables WHERE schema_id = SCHEMA_ID(N'dbo');");
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));
        return result;
    }

    private static async Task<Dictionary<string, ColumnRow>> LoadColumnsAsync(Func<string, DbCommand> createCmd)
    {
        var result = new Dictionary<string, ColumnRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("""
            SELECT t.name, c.name, tp.name, c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity
            FROM sys.tables t
            JOIN sys.columns c ON c.object_id = t.object_id
            JOIN sys.types tp ON tp.user_type_id = c.user_type_id
            WHERE t.schema_id = SCHEMA_ID(N'dbo');
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var key = $"{reader.GetString(0)}.{reader.GetString(1)}";
            result[key] = new ColumnRow(
                reader.GetString(2), reader.GetInt16(3), reader.GetByte(4), reader.GetByte(5),
                reader.GetBoolean(6), reader.GetBoolean(7));
        }
        return result;
    }

    private static async Task<Dictionary<string, string>> LoadPrimaryKeysAsync(Func<string, DbCommand> createCmd)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("""
            SELECT t.name,
                (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                 FROM sys.index_columns ic
                 JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                 WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0)
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
            WHERE t.schema_id = SCHEMA_ID(N'dbo');
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result[reader.GetString(0)] = reader.IsDBNull(1) ? "" : reader.GetString(1);
        return result;
    }

    private static async Task<List<ForeignKeyRow>> LoadForeignKeysAsync(Func<string, DbCommand> createCmd)
    {
        var result = new List<ForeignKeyRow>();
        await using var cmd = createCmd("""
            SELECT fk.name,
                   OBJECT_NAME(fk.parent_object_id),
                   COL_NAME(fkc.parent_object_id, fkc.parent_column_id),
                   OBJECT_NAME(fk.referenced_object_id),
                   COL_NAME(fkc.referenced_object_id, fkc.referenced_column_id),
                   fk.delete_referential_action_desc,
                   fk.is_disabled
            FROM sys.foreign_keys fk
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            WHERE OBJECT_SCHEMA_NAME(fk.parent_object_id) = N'dbo';
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new ForeignKeyRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetBoolean(6)));
        }
        return result;
    }

    private static async Task<Dictionary<string, CheckRow>> LoadCheckConstraintsAsync(Func<string, DbCommand> createCmd)
    {
        var result = new Dictionary<string, CheckRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("""
            SELECT OBJECT_NAME(cc.parent_object_id), cc.name, cc.is_disabled, cc.is_not_trusted, cc.definition
            FROM sys.check_constraints cc
            WHERE OBJECT_SCHEMA_NAME(cc.parent_object_id) = N'dbo';
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[$"{reader.GetString(0)}.{reader.GetString(1)}"] = new CheckRow(
                reader.GetBoolean(2), reader.GetBoolean(3), reader.GetString(4));
        }
        return result;
    }

    private static async Task<List<IndexRow>> LoadIndexesAsync(Func<string, DbCommand> createCmd)
    {
        var result = new List<IndexRow>();
        await using var cmd = createCmd("""
            SELECT t.name, i.name, i.is_primary_key, i.is_unique,
                ISNULL((SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
                        FROM sys.index_columns ic
                        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0), ''),
                ISNULL((SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.index_column_id)
                        FROM sys.index_columns ic
                        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1), ''),
                i.filter_definition
            FROM sys.tables t
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id > 0 AND i.name IS NOT NULL
            WHERE t.schema_id = SCHEMA_ID(N'dbo');
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add(new IndexRow(
                reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6)));
        }
        return result;
    }

    private static async Task<Dictionary<string, string>> LoadDefaultsAsync(Func<string, DbCommand> createCmd)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("""
            SELECT OBJECT_NAME(d.parent_object_id), c.name, d.definition
            FROM sys.default_constraints d
            JOIN sys.columns c ON c.object_id = d.parent_object_id AND c.column_id = d.parent_column_id
            WHERE OBJECT_SCHEMA_NAME(d.parent_object_id) = N'dbo';
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result[$"{reader.GetString(0)}.{reader.GetString(1)}"] = reader.GetString(2);
        return result;
    }

    private static async Task<Dictionary<string, SequenceRow>> LoadSequencesAsync(Func<string, DbCommand> createCmd)
    {
        var result = new Dictionary<string, SequenceRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("""
            SELECT name, TYPE_NAME(system_type_id), CAST(start_value AS bigint), CAST(increment AS bigint)
            FROM sys.sequences
            WHERE schema_id = SCHEMA_ID(N'dbo');
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result[reader.GetString(0)] = new SequenceRow(reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3));
        return result;
    }

    private static async Task<Dictionary<string, TriggerRow>> LoadTriggersAsync(Func<string, DbCommand> createCmd)
    {
        var result = new Dictionary<string, TriggerRow>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = createCmd("""
            SELECT tr.name, OBJECT_NAME(tr.parent_id), tr.is_disabled, tr.is_instead_of_trigger,
                ISNULL((SELECT STRING_AGG(te.type_desc, ',') WITHIN GROUP (ORDER BY te.type_desc)
                        FROM sys.trigger_events te WHERE te.object_id = tr.object_id), ''),
                ISNULL(OBJECT_DEFINITION(tr.object_id), '')
            FROM sys.triggers tr
            WHERE tr.parent_class = 1 AND OBJECT_SCHEMA_NAME(tr.parent_id) = N'dbo';
            """);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result[reader.GetString(0)] = new TriggerRow(
                reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetString(4), reader.GetString(5));
        }
        return result;
    }

    private static async Task<bool> ExistsAsync(Func<string, DbCommand> createCmd, string sql)
    {
        await using var command = createCmd(sql);
        return await command.ExecuteScalarAsync() is not null;
    }

    private static string NormalizeSql(string sql)
    {
        var collapsed = WhitespaceRegex().Replace(sql.Trim(), " ");
        collapsed = PunctuationSpaceRegex().Replace(collapsed, "$1");
        return collapsed;
    }

    private static string NormalizeTriggerSql(string sql)
    {
        var normalized = NormalizeSql(sql);
        // Normalize redundant leading semicolon before CTE (e.g. ";WITH" vs "WITH" after a statement terminator)
        normalized = normalized.Replace(";;", ";", StringComparison.Ordinal);
        return normalized;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"\s*([=<>(),;+])\s*")]
    private static partial Regex PunctuationSpaceRegex();
}
