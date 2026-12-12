# RMS database changes

The populated `RMS` database on `(localdb)\MSSQLLocalDB` is the compatibility baseline. The backend does not alter the database when it starts. The EF chain begins at `20261125205907_InitialRmsSchema`; its `Up` creates the complete fresh schema, lookup rows, SQL Server sequences, constraints, indexes, and triggers. It is **never** run against the populated RMS database.

## EF baseline adoption review gate

The 2026-11-25 pre-adoption `COPY_ONLY, CHECKSUM` backup is `outputs/RMS_pre_ef_baseline_20261125_225528.bak`. Before any history write, review that backup, the inventory recorded in this sprint (nine tables, two sequences, five enabled triggers, no computed columns, three defaults, and the expected indexes), and the following adoption rule:

1. `--apply-migrations` is development-only and accepts only integrated-security `(localdb)\MSSQLLocalDB`, catalog `RMS`, with no SQL login or attached database file.
2. If RMS exists without `__EFMigrationsHistory`, it refuses to migrate. It only proceeds with the explicit `--adopt-existing-baseline` flag.
3. Adoption performs a read-only verifier for tables, SQL Server triggers, sequences, computed columns, defaults, indexes, response-message width, and leave policy. A mismatch aborts without history changes.
4. Only after a clean verifier does it create `__EFMigrationsHistory` and insert the initial migration row in one transaction. It does not execute the initial migration `Up`.
5. Later normal `--apply-migrations` calls require that exact baseline row, then apply only future migrations.

### Unknown-object policy during baseline adoption

The verifier fails closed on any unmanaged user-defined database object rather than silently accepting it:

| Object type | Policy | Rationale |
| --- | --- | --- |
| Additional user table (any schema, except `dbo.__EFMigrationsHistory`) | **Rejected** | Indicates an untracked module, wrong target database, or unmanaged schema coupling outside the 9-table RMS baseline. |
| User view (`sys.views`, `is_ms_shipped = 0`) | **Rejected** | Views (especially `WITH SCHEMABINDING`) can block future EF table/column migrations or break silently on schema changes. Legacy RMS contains 0 views. |
| Stored procedure (`sys.procedures`, `is_ms_shipped = 0`) and user functions/synonyms | **Rejected** | External programmability can bypass API business rules or depend on legacy column layouts. Legacy RMS contains 0 procedures, functions, or synonyms. |
| User-defined type (`sys.types`, `is_user_defined = 1`) | **Rejected** | Custom alias or table types indicate unmanaged SQL coupling outside the EF Core model. Legacy RMS contains 0 user-defined types. |
| Database-level trigger (`sys.triggers`, `parent_class = 0`, `is_ms_shipped = 0`) | **Rejected** | DDL triggers intercept `CREATE`/`ALTER`/`DROP` operations and can block or mutate future EF Core migrations. Legacy RMS contains 0 database-level triggers. |
| Extra sequences or table triggers | **Rejected** | Only the 2 RMS ID sequences and 5 verified RMS integrity triggers in `dbo` are part of the baseline. |
| `dbo.__EFMigrationsHistory` | **Explicitly ignored by verifier** | System-managed EF Core history table (checked separately by `RmsMigrationRunner` to enforce one-time adoption). |

> **Historical Reference Only (Superseded for Live Adoption):** The bare CLI examples below reflect the original Phase 1/2 developer workflow and omit `--no-launch-profile`, effective connection-target validation, external ingress isolation, and dual-copy backup manifests. For any live `RMS` adoption or rollback window, follow [LIVE_ADOPTION_RUNBOOK.md](LIVE_ADOPTION_RUNBOOK.md) exclusively (which enforces `--no-launch-profile` on Stages F/H/I/J and explicit `--launch-profile http` validation on Stage K).

```powershell
# Historical developer example — fresh empty LocalDB RMS (for live adoption, use LIVE_ADOPTION_RUNBOOK.md with --no-launch-profile):
dotnet run --project RMS-BACKEND -- --apply-migrations

# Historical developer example — existing RMS baseline adoption (for live adoption, use LIVE_ADOPTION_RUNBOOK.md with --no-launch-profile):
dotnet run --project RMS-BACKEND -- --apply-migrations --adopt-existing-baseline
```

`UseSqlOutputClause(false)` is explicitly configured for the three trigger-backed EF entities (`Employees`, `Statuses`, and `Transactions`), so EF does not generate incompatible SQL Server `OUTPUT` statements. The migration baseline preserves the trigger behavior; it does not turn off generated values or bypass triggers.

The `--allow-disposable-database` switch exists solely for isolated validation databases whose names start with `RMS_EF_Test_`; it does not broaden the production/adoption target. Never use it for an original RMS database.

## Rollback policy

- `20261125205907_InitialRmsSchema` represents an existing RMS schema baseline.
- `20261126160943_ConvergeRmsSchema` reconciles pre-existing RMS baseline objects (`LoginAttempts`, `CK_RMS_Employees_EmploymentDate`, `IX_Employees_DepartmentID`, `IX_Employees_ManagerId`) across fresh and adopted-legacy paths.
- Both migrations are **intentionally non-reversible**: their `Down()` methods fail immediately with `NotSupportedException` before generating any destructive SQL operations (so rollback can never drop pre-existing baseline tables, constraints, or indexes).
- **`dotnet ef database update 0` (or downgrading past `20261126160943_ConvergeRmsSchema`) is prohibited** against any RMS database.
- **Recovery must use a verified backup and restore procedure:** restore a verified `COPY_ONLY, CHECKSUM` backup to an isolated database first, review the data gap, and obtain explicit approval before replacing any live database.
- **Forward corrective migrations** are the supported schema-change strategy for all subsequent schema updates.

## Phase 2 Schema Convergence & Ownership Boundaries

Both fresh EF databases and adopted legacy RMS databases converge through `20261126160943_ConvergeRmsSchema` to one identical logical schema.

### Schema ownership split

- **EF Core model-managed (`ApplicationDbContext` + `ApplicationDbContextModelSnapshot`):**
  - All 9 tables (including `dbo.LoginAttempts` via `RMS_BACKEND.Models.LoginAttempt`; runtime throttling writes remain atomic raw SQL in `LoginAttemptGuard.cs`), all 57 columns, all 9 primary keys, all 12 foreign keys (`NO_ACTION`), all 13 check constraints (including `CK_RMS_Employees_EmploymentDate` and `CK_LoginAttempts_Count`), all 3 column defaults, unfiltered `Employees(Code)` uniqueness, and all 8 approved nonclustered indexes.
  - `ForeignKeyIndexConvention` is explicitly removed in `ApplicationDbContext.ConfigureConventions` so every non-PK index must be declared intentionally via `.HasIndex(...)`.
- **Intentionally SQL-managed (created in `20261125205907_InitialRmsSchema` and structurally verified by `RmsSchemaVerifier`):**
  - 2 SQL Server sequences (`dbo.RMS_EmployeeIdSequence`, `dbo.RMS_TransactionIdSequence`).
  - 5 integrity triggers (`trg_RMS_Employees_DepartmentDomain`, `trg_RMS_Employees_NoManagerCycle`, `trg_RMS_Statuses_ReferencedDomain`, `trg_RMS_Transactions_NoOverlap`, `trg_RMS_Transactions_StatusDomain`).
  - 18 static lookup seed rows (`EmployeeLevels` 2, `Statuses` 11, `TransactionTypes` 5).

### Converged index decisions

| Index | Table | Decision | Rationale |
| --- | --- | --- | --- |
| `IX_Employees_ManagerId` | `Employees` | **Keep (both paths)** | Heavily queried by manager team views, subordinate checks, leave balances, dashboard manager filters, and hierarchy cycle trigger. |
| `IX_Employees_DepartmentID` | `Employees` | **Keep (both paths)** | Frequently queried by substitute lookup, department leave balances, department transaction/dashboard filters, and status-domain trigger. |
| `IX_RequestDecisionAudit_TransactionId1` | `RequestDecisionAudit` | **Remove** | Strictly redundant duplicate of leading key `TransactionId` in `IX_RequestDecisionAudit_TransactionId (TransactionId, OccurredUtc)`. |
| `IX_Employees_EmployeeLevelId` | `Employees` | **Remove** | Unused by queries; 2-value low cardinality. |
| `IX_MedicalDocuments_UploadedByEmployeeId` | `MedicalDocuments` | **Remove** | Unused by queries; employees are soft-deleted. |
| `IX_RequestDecisionAudit_ActorEmployeeId` | `RequestDecisionAudit` | **Remove** | Unused by queries; write overhead on audit appends. |
| `IX_Transactions_SubstituteEmployeeId` | `Transactions` | **Remove** | Unused by queries; nullable FK on highest-write table. |
| `IX_Transactions_TransactionTypesID` | `Transactions` | **Remove** | Unused by queries; 5-value low cardinality on highest-write table. |

### Legacy vs. EF physical constraint name strategy

Physical names for legacy PKs (`PK__*`), legacy FKs (`FK__Employees__*`, `FK__Transacti__*`, `FK_AuthSessions_Employees`), and `Employees.Code` uniqueness (`UQ__Employee__*` vs. EF `IX_Employees_Code`) are intentionally **not** cosmetically renamed. Any future migration that alters or drops a pre-existing FK, PK, or unique constraint must resolve its physical name from SQL Server catalog views (`sys.foreign_keys` + `sys.foreign_key_columns`, `sys.key_constraints`, `sys.indexes` + `sys.index_columns` + `sys.columns`) by logical `(parent_table, column, referenced_table)` rather than hardcoding EF convention names:

```sql
-- Example metadata-based FK lookup pattern for future migrations
DECLARE @fk sysname;
SELECT @fk = fk.name
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
WHERE OBJECT_SCHEMA_NAME(fk.parent_object_id) = N'dbo'
  AND OBJECT_NAME(fk.parent_object_id) = N'AuthSessions'
  AND COL_NAME(fkc.parent_object_id, fkc.parent_column_id) = N'EmployeeId'
  AND OBJECT_NAME(fk.referenced_object_id) = N'Employees';
IF @fk IS NOT NULL
BEGIN
    DECLARE @sql nvarchar(max) = N'ALTER TABLE [dbo].[AuthSessions] DROP CONSTRAINT ' + QUOTENAME(@fk) + N';';
    EXEC sp_executesql @sql;
END
```

Before a schema/data migration, take a `COPY_ONLY` backup with `CHECKSUM`, note employee/transaction counts and key relationships, and verify the backup. The pre-repair backup is stored outside OneDrive at `C:/Users/workstation/AppData/Local/RMS-Repair-Backups/RMS_20261004_pre_repair.bak`; `RESTORE VERIFYONLY WITH CHECKSUM` succeeded. That check validates backup readability, **not** a complete restore. A restore drill needs an isolated authorized database, which is outside the current `RMS`-only test authorization.

Run the validation against the only authorized test database:

```powershell
sqlcmd -S '(localdb)\MSSQLLocalDB' -d RMS -E -b -i 'RMS-BACKEND\Database\001_baseline_validation.sql'
```

After changing mappings, run the live `SchemaCompatibility` test. Do not use `EnsureCreated` or `Migrate` against populated `RMS`: either could misrepresent the existing schema as a newly applied migration. Future changes should have a versioned forward script, preflight data checks, postflight assertions, an idempotence rule, and an explicit rollback script or backup-restore procedure. Destructive contraction is a separate reviewed step. Never silently retry or hide a migration error on application startup.

## Applied additive changes on the authorized test database

Run every script with `sqlcmd -S '(localdb)\MSSQLLocalDB' -d RMS -E -b -i '<script>'`, after a fresh verified `COPY_ONLY, CHECKSUM` backup. Every forward script refuses a second application and non-`RMS` databases. Never rerun a failed step without inspecting whether it committed.

| Script | Change | Rollback rule |
| --- | --- | --- |
| `002_auth_sessions.sql` | Expiring, revocable bearer sessions | Remove only after archiving/removing sessions |
| `003_integrity_constraints.sql` | Domain/date/password/self-manager checks and triggers | Inspect dependent data before dropping constraints |
| `004_request_integrity_ids.sql` | Overlap protection, ID sequences and indexes | Keep sequence values and transaction history before rollback |
| `005_medical_documents.sql` | Medical evidence with transaction/employee FKs | Refuses rollback with documents present |
| `006_login_attempt_guard.sql` | Shared account-rate-limit counters | Refuses rollback with counters present |
| `007_request_decision_audit.sql` | Approver/rejecter identity and status transition trail | Refuses rollback with decisions present |
| `008_manager_hierarchy.sql` | Rejects multi-level manager cycles (preflight and trigger) | Drops only the new trigger; keeps employee relationships |
| `010_leave_policy_and_response_message.sql` | Expands `Transactions.ResponseMessage` to 1,000 characters and corrects Unpaid Leave to neutral balance impact | Restore the verified pre-migration backup if rollback is required |

The verified backup immediately before `007` is `C:/Users/workstation/AppData/Local/RMS-Repair-Backups/RMS_20261005_pre_decision_audit.bak`. Its `RESTORE VERIFYONLY WITH CHECKSUM` succeeded. Existing historical approvals cannot be attributed to an actor retrospectively, so `007` intentionally leaves them unchanged; newly processed decisions receive audit rows. A `RESTORE VERIFYONLY` is not a restore drill. A complete restore drill still requires a separately authorized isolated database.

The verified backup immediately before `008` is `C:/Users/workstation/AppData/Local/RMS-Repair-Backups/RMS_20261005_pre_hierarchy.bak`. The preflight found zero existing manager cycles. The API also returns a validation error for cycles; the database trigger protects direct SQL writes and races.

## User-requested test-only password reset (data, not schema)

`009_test_plaintext_password_reset.sql` updates only credential values in the existing `Employees.Password` column and revokes active sessions. It does not alter a table definition. The user explicitly requested plaintext and a shared value in the disposable `RMS` test database; do not use this policy for production. Supply the password through SQLCMD variable `RMS_TEST_PASSWORD` at execution and keep the value out of the repository. The script refuses a non-RMS database, unexpected credential formats, and blank/short values; rerunning it with the same value makes no further credential changes.

Before applying it, `C:/Users/workstation/AppData/Local/RMS-Repair-Backups/RMS_20261005_pre_plaintext_passwords.bak` was created with `COPY_ONLY, CHECKSUM` and passed `RESTORE VERIFYONLY WITH CHECKSUM`. Immediately after application, five of five employees had the requested value, 242 active sessions were revoked, and the transaction count remained four. The backup is the rollback source; restoring the entire database later would also discard later test changes, so any rollback must account for subsequent data first. See `RMS_Database_Schema_Review.md` for the team-facing schema summary.
