using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RMS_BACKEND.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialRmsSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EmployeeLevels",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    LevelName = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    AnnualLeaveEntitlement = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EmployeeLevels", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Statuses",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    StatusName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    StatusType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Statuses", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TransactionTypes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    TransactionTypeName = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Unit = table.Column<decimal>(type: "decimal(5,2)", nullable: false),
                    Sign = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TransactionTypes", x => x.Id);
                    table.CheckConstraint("CK_RMS_TransactionTypes_Sign", "[Sign] IN (-1,0,1)");
                    table.CheckConstraint("CK_RMS_TransactionTypes_Unit", "[Unit] > 0");
                });

            migrationBuilder.CreateTable(
                name: "Employees",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Password = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    DateOfEmployment = table.Column<DateTime>(type: "datetime2", nullable: false),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false, defaultValue: false),
                    EmployeeRole = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    EmployeeLevelId = table.Column<int>(type: "int", nullable: false),
                    ManagerId = table.Column<int>(type: "int", nullable: true),
                    DepartmentID = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Employees", x => x.Id);
                    table.CheckConstraint("CK_RMS_Employees_ManagerNotSelf", "[ManagerId] IS NULL OR [ManagerId] <> [Id]");
                    table.CheckConstraint("CK_RMS_Employees_PasswordNotEmpty", "LEN(LTRIM(RTRIM([Password]))) > 0");
                    table.CheckConstraint("CK_RMS_Employees_Role", "[EmployeeRole] IN (0,1)");
                    table.ForeignKey(
                        name: "FK_Employees_EmployeeLevels_EmployeeLevelId",
                        column: x => x.EmployeeLevelId,
                        principalTable: "EmployeeLevels",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Employees_Employees_ManagerId",
                        column: x => x.ManagerId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Employees_Statuses_DepartmentID",
                        column: x => x.DepartmentID,
                        principalTable: "Statuses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AuthSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TokenHash = table.Column<byte[]>(type: "varbinary(32)", nullable: false),
                    EmployeeId = table.Column<int>(type: "int", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    RevokedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuthSessions", x => x.Id);
                    table.CheckConstraint("CK_AuthSessions_Expiry", "[ExpiresUtc] > [CreatedUtc]");
                    table.ForeignKey(
                        name: "FK_AuthSessions_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "Transactions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    TransactionTypesID = table.Column<int>(type: "int", nullable: false),
                    StartDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    EndDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SubstituteEmployeeId = table.Column<int>(type: "int", nullable: true),
                    LeaveRationale = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    ResponseDate = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ResponseMessage = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    StatusID = table.Column<int>(type: "int", nullable: false),
                    CreationDate = table.Column<DateTime>(type: "datetime2", nullable: false, defaultValueSql: "GETDATE()"),
                    EmployeeId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Transactions", x => x.Id);
                    table.CheckConstraint("CK_RMS_Transactions_Dates", "[EndDate] >= [StartDate]");
                    table.ForeignKey(
                        name: "FK_Transactions_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Transactions_Employees_SubstituteEmployeeId",
                        column: x => x.SubstituteEmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Transactions_Statuses_StatusID",
                        column: x => x.StatusID,
                        principalTable: "Statuses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Transactions_TransactionTypes_TransactionTypesID",
                        column: x => x.TransactionTypesID,
                        principalTable: "TransactionTypes",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MedicalDocuments",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TransactionId = table.Column<int>(type: "int", nullable: false),
                    UploadedByEmployeeId = table.Column<int>(type: "int", nullable: false),
                    OriginalName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    MimeType = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    SizeBytes = table.Column<int>(type: "int", nullable: false),
                    Sha256 = table.Column<byte[]>(type: "varbinary(32)", nullable: false),
                    Content = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    UploadedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MedicalDocuments", x => x.Id);
                    table.CheckConstraint("CK_MedicalDocuments_ContentSize", "DATALENGTH([Content])=[SizeBytes]");
                    table.CheckConstraint("CK_MedicalDocuments_Size", "[SizeBytes] > 0 AND [SizeBytes] <= 10485760");
                    table.ForeignKey(
                        name: "FK_MedicalDocuments_Employees_UploadedByEmployeeId",
                        column: x => x.UploadedByEmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MedicalDocuments_Transactions_TransactionId",
                        column: x => x.TransactionId,
                        principalTable: "Transactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RequestDecisionAudit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TransactionId = table.Column<int>(type: "int", nullable: false),
                    ActorEmployeeId = table.Column<int>(type: "int", nullable: false),
                    Action = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    FromStatusId = table.Column<int>(type: "int", nullable: false),
                    ToStatusId = table.Column<int>(type: "int", nullable: false),
                    OccurredUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ResponseMessage = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RequestDecisionAudit", x => x.Id);
                    table.CheckConstraint("CK_RequestDecisionAudit_Action", "[Action] IN (N'Approve', N'Reject')");
                    table.CheckConstraint("CK_RequestDecisionAudit_Transition", "[FromStatusId] <> [ToStatusId]");
                    table.ForeignKey(
                        name: "FK_RequestDecisionAudit_Employees_ActorEmployeeId",
                        column: x => x.ActorEmployeeId,
                        principalTable: "Employees",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RequestDecisionAudit_Transactions_TransactionId",
                        column: x => x.TransactionId,
                        principalTable: "Transactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuthSessions_EmployeeId_ExpiresUtc",
                table: "AuthSessions",
                columns: new[] { "EmployeeId", "ExpiresUtc" });

            migrationBuilder.CreateIndex(
                name: "UX_AuthSessions_TokenHash",
                table: "AuthSessions",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Employees_Code",
                table: "Employees",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Employees_DepartmentID",
                table: "Employees",
                column: "DepartmentID");

            migrationBuilder.CreateIndex(
                name: "IX_Employees_EmployeeLevelId",
                table: "Employees",
                column: "EmployeeLevelId");

            migrationBuilder.CreateIndex(
                name: "IX_Employees_ManagerId",
                table: "Employees",
                column: "ManagerId");

            migrationBuilder.CreateIndex(
                name: "IX_MedicalDocuments_TransactionId",
                table: "MedicalDocuments",
                column: "TransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_MedicalDocuments_UploadedByEmployeeId",
                table: "MedicalDocuments",
                column: "UploadedByEmployeeId");

            migrationBuilder.CreateIndex(
                name: "IX_RequestDecisionAudit_ActorEmployeeId",
                table: "RequestDecisionAudit",
                column: "ActorEmployeeId");

            migrationBuilder.CreateIndex(
                name: "IX_RequestDecisionAudit_TransactionId",
                table: "RequestDecisionAudit",
                columns: new[] { "TransactionId", "OccurredUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_RequestDecisionAudit_TransactionId1",
                table: "RequestDecisionAudit",
                column: "TransactionId");

            migrationBuilder.CreateIndex(
                name: "IX_RMS_Transactions_Employee_Dates",
                table: "Transactions",
                columns: new[] { "EmployeeId", "StartDate", "EndDate" })
                .Annotation("SqlServer:Include", new[] { "StatusID" });

            migrationBuilder.CreateIndex(
                name: "IX_RMS_Transactions_Status_Start",
                table: "Transactions",
                columns: new[] { "StatusID", "StartDate" })
                .Annotation("SqlServer:Include", new[] { "EmployeeId", "EndDate" });

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_SubstituteEmployeeId",
                table: "Transactions",
                column: "SubstituteEmployeeId");

            migrationBuilder.CreateIndex(
                name: "IX_Transactions_TransactionTypesID",
                table: "Transactions",
                column: "TransactionTypesID");

            // These objects are intentionally part of the initial migration: a fresh database
            // must have the same SQL Server protections as the adopted RMS baseline.
            migrationBuilder.CreateTable(
                name: "LoginAttempts",
                columns: table => new
                {
                    AccountHash = table.Column<byte[]>(type: "varbinary(32)", nullable: false),
                    WindowStartUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    AttemptCount = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LoginAttempts", x => x.AccountHash);
                    table.CheckConstraint("CK_LoginAttempts_Count", "[AttemptCount] BETWEEN 0 AND 6");
                });

            migrationBuilder.CreateSequence<int>(
                name: "RMS_EmployeeIdSequence",
                startValue: 1L);
            migrationBuilder.CreateSequence<int>(
                name: "RMS_TransactionIdSequence",
                startValue: 1L);

            migrationBuilder.InsertData(
                table: "EmployeeLevels",
                columns: new[] { "Id", "AnnualLeaveEntitlement", "LevelName" },
                values: new object[,] { { 1, 15, "A" }, { 2, 24, "B" } });
            migrationBuilder.InsertData(
                table: "Statuses",
                columns: new[] { "Id", "StatusName", "StatusType" },
                values: new object[,] {
                    { 1, "Pending", "TransactionStatus" }, { 2, "Pending HR", "TransactionStatus" },
                    { 3, "Approved by HR", "TransactionStatus" }, { 4, "Rejected by Manager", "TransactionStatus" },
                    { 5, "Rejected by HR", "TransactionStatus" }, { 6, "Cancelled by Employee", "TransactionStatus" },
                    { 7, "Quality", "Department" }, { 8, "Production", "Department" }, { 9, "IT", "Department" },
                    { 10, "HR", "Department" }, { 11, "Board", "Department" }
                });
            migrationBuilder.InsertData(
                table: "TransactionTypes",
                columns: new[] { "Id", "Sign", "TransactionTypeName", "Unit" },
                values: new object[,] {
                    { 1, 0, "Sick Leave", 1.0m }, { 2, -1, "Annual Leave", 1.0m },
                    { 3, -1, "Half Day", 0.5m }, { 4, 1, "Bonus Leave", 1.0m }, { 5, 0, "Unpaid Leave", 1.0m }
                });

            migrationBuilder.Sql("ALTER TABLE dbo.Employees ADD CONSTRAINT CK_RMS_Employees_EmploymentDate CHECK(DateOfEmployment <= CONVERT(date,GETDATE()));");
            migrationBuilder.Sql(@"CREATE TRIGGER dbo.trg_RMS_Employees_DepartmentDomain ON dbo.Employees AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Statuses s ON s.Id=i.DepartmentID WHERE s.StatusType <> N'Department') THROW 51017, 'DepartmentID must reference a Department status.', 1; END;");
            migrationBuilder.Sql(@"CREATE TRIGGER dbo.trg_RMS_Transactions_StatusDomain ON dbo.Transactions AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Statuses s ON s.Id=i.StatusID WHERE s.StatusType <> N'TransactionStatus') THROW 51018, 'StatusID must reference a TransactionStatus.', 1; END;");
            migrationBuilder.Sql(@"CREATE TRIGGER dbo.trg_RMS_Statuses_ReferencedDomain ON dbo.Statuses AFTER UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Employees e ON e.DepartmentID=i.Id WHERE i.StatusType <> N'Department') OR EXISTS(SELECT 1 FROM inserted i JOIN dbo.Transactions t ON t.StatusID=i.Id WHERE i.StatusType <> N'TransactionStatus') THROW 51019, 'Referenced status cannot change to a conflicting domain.', 1; END;");
            migrationBuilder.Sql(@"CREATE TRIGGER dbo.trg_RMS_Transactions_NoOverlap ON dbo.Transactions AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; IF EXISTS(SELECT 1 FROM inserted i JOIN dbo.Transactions t WITH (UPDLOCK,HOLDLOCK,INDEX(IX_RMS_Transactions_Employee_Dates)) ON t.EmployeeId=i.EmployeeId AND t.Id<>i.Id WHERE i.StatusID IN (1,2,3) AND t.StatusID IN (1,2,3) AND t.StartDate < DATEADD(day,1,CAST(i.EndDate AS date)) AND i.StartDate < DATEADD(day,1,CAST(t.EndDate AS date))) THROW 51043, 'Active leave requests may not overlap for one employee.', 1; END;");
            migrationBuilder.Sql(@"CREATE TRIGGER dbo.trg_RMS_Employees_NoManagerCycle ON dbo.Employees AFTER INSERT, UPDATE AS BEGIN SET NOCOUNT ON; DECLARE @invalid bit=0; WITH chain AS (SELECT Id AS RootId, ManagerId, 0 AS Depth FROM inserted WHERE ManagerId IS NOT NULL UNION ALL SELECT c.RootId, e.ManagerId, c.Depth+1 FROM chain c JOIN dbo.Employees e ON e.Id=c.ManagerId WHERE c.ManagerId<>c.RootId AND c.Depth<100) SELECT @invalid=1 FROM chain WHERE ManagerId=RootId OR Depth=100 OPTION (MAXRECURSION 100); IF @invalid=1 THROW 51093, 'Manager hierarchy cannot contain a cycle or exceed 100 levels.', 1; END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Deliberately destructive; see Database/MIGRATIONS.md. Production rollback is a restore
            // or a forward corrective migration, not execution of this method against a populated DB.
            migrationBuilder.DropSequence(name: "RMS_EmployeeIdSequence");
            migrationBuilder.DropSequence(name: "RMS_TransactionIdSequence");
            migrationBuilder.DropTable(name: "LoginAttempts");
            migrationBuilder.DropTable(
                name: "AuthSessions");

            migrationBuilder.DropTable(
                name: "MedicalDocuments");

            migrationBuilder.DropTable(
                name: "RequestDecisionAudit");

            migrationBuilder.DropTable(
                name: "Transactions");

            migrationBuilder.DropTable(
                name: "Employees");

            migrationBuilder.DropTable(
                name: "TransactionTypes");

            migrationBuilder.DropTable(
                name: "EmployeeLevels");

            migrationBuilder.DropTable(
                name: "Statuses");
        }
    }
}
