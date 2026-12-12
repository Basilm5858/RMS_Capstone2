using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RMS_BACKEND.Data.Migrations
{
    /// <inheritdoc />
    public partial class ConvergeRmsSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 1. Drop redundant / unapproved EF convention indexes if present (fresh EF DBs drop them; adopted legacy DBs no-op).
            DropIndexIfExists(migrationBuilder, "Transactions", "IX_Transactions_SubstituteEmployeeId");
            DropIndexIfExists(migrationBuilder, "Transactions", "IX_Transactions_TransactionTypesID");
            DropIndexIfExists(migrationBuilder, "RequestDecisionAudit", "IX_RequestDecisionAudit_ActorEmployeeId");
            DropIndexIfExists(migrationBuilder, "RequestDecisionAudit", "IX_RequestDecisionAudit_TransactionId1");
            DropIndexIfExists(migrationBuilder, "MedicalDocuments", "IX_MedicalDocuments_UploadedByEmployeeId");
            DropIndexIfExists(migrationBuilder, "Employees", "IX_Employees_EmployeeLevelId");

            // 2. Ensure the two approved query-justified FK indexes exist on both fresh and adopted legacy databases.
            CreateSingleColumnIndexIfMissing(migrationBuilder, "Employees", "IX_Employees_DepartmentID", "DepartmentID");
            CreateSingleColumnIndexIfMissing(migrationBuilder, "Employees", "IX_Employees_ManagerId", "ManagerId");

            // 3. Ensure EF-owned dbo.LoginAttempts and its check constraint exist without rebuilding or losing existing rows.
            migrationBuilder.Sql("""
                IF OBJECT_ID(N'dbo.LoginAttempts', N'U') IS NULL
                BEGIN
                    CREATE TABLE [dbo].[LoginAttempts] (
                        [AccountHash] varbinary(32) NOT NULL,
                        [WindowStartUtc] datetime2 NOT NULL,
                        [AttemptCount] int NOT NULL,
                        CONSTRAINT [PK_LoginAttempts] PRIMARY KEY ([AccountHash]),
                        CONSTRAINT [CK_LoginAttempts_Count] CHECK ([AttemptCount] BETWEEN 0 AND 6)
                    );
                END
                ELSE IF NOT EXISTS (
                    SELECT 1
                    FROM sys.check_constraints
                    WHERE parent_object_id = OBJECT_ID(N'dbo.LoginAttempts')
                      AND name = N'CK_LoginAttempts_Count')
                BEGIN
                    ALTER TABLE [dbo].[LoginAttempts] WITH CHECK
                        ADD CONSTRAINT [CK_LoginAttempts_Count] CHECK ([AttemptCount] BETWEEN 0 AND 6);
                END
                """);

            // 4. Ensure EF-tracked CK_RMS_Employees_EmploymentDate exists without creating a duplicate.
            migrationBuilder.Sql("""
                IF NOT EXISTS (
                    SELECT 1
                    FROM sys.check_constraints
                    WHERE parent_object_id = OBJECT_ID(N'dbo.Employees')
                      AND name = N'CK_RMS_Employees_EmploymentDate')
                BEGIN
                    ALTER TABLE [dbo].[Employees] WITH CHECK
                        ADD CONSTRAINT [CK_RMS_Employees_EmploymentDate] CHECK ([DateOfEmployment] <= CONVERT(date, GETDATE()));
                END
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException(
                "20261126160943_ConvergeRmsSchema reconciles pre-existing RMS baseline objects across fresh and adopted-legacy paths " +
                "and is intentionally non-reversible because rollback cannot safely distinguish pre-existing baseline objects from " +
                "migration-created objects. Use a verified backup and restore procedure or a forward corrective migration instead.");
        }

        private static void DropIndexIfExists(MigrationBuilder migrationBuilder, string table, string indexName)
        {
            migrationBuilder.Sql($"""
                IF EXISTS (
                    SELECT 1
                    FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'dbo.{table}')
                      AND name = N'{indexName}')
                BEGIN
                    DROP INDEX [{indexName}] ON [dbo].[{table}];
                END
                """);
        }

        private static void CreateSingleColumnIndexIfMissing(MigrationBuilder migrationBuilder, string table, string indexName, string column)
        {
            migrationBuilder.Sql($"""
                IF NOT EXISTS (
                    SELECT 1
                    FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'dbo.{table}')
                      AND name = N'{indexName}')
                BEGIN
                    CREATE NONCLUSTERED INDEX [{indexName}] ON [dbo].[{table}] ([{column}]);
                END
                """);
        }
    }
}
