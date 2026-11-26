# RMS — Live Database EF Core Adoption Runbook & Recovery Plan

This runbook governs the one-time EF Core baseline adoption and Phase 2 schema convergence for the primary `RMS` database on `(localdb)\MSSQLLocalDB`.

- **Migration chain:**
  1. `20261125205907_InitialRmsSchema` (adopted without executing `Up()`)
  2. `20261126160943_ConvergeRmsSchema` (applied forward via `--apply-migrations`)
- **Latest verified preflight backup:** `outputs/RMS_pre_live_adoption_20261126_191403.bak` (`COPY_ONLY, CHECKSUM`, `6,511,104` bytes, verified via `RESTORE VERIFYONLY WITH CHECKSUM` and an isolated disposable restore + adoption + convergence drill on `2026-11-26`).
- **Safety invariant:** Never execute `dotnet ef database update 0`, `EnsureCreated()`, or `EnsureDeleted()` against `RMS`.

---

## 1. Live Adoption Runbook (Stages A–I)

Execute all commands from the repository root (`C:\Users\basil\Downloads\RMS\RMS`) on the approved branch (`codex/rms-schema-convergence`, commit `c4a1f7a` or its reviewed successor) with `ASPNETCORE_ENVIRONMENT=Development`.

### Stage A — Take and Verify a Fresh Backup

*(If any writes occurred after the preflight backup, a fresh backup is mandatory before Stage C.)*

```powershell
$ts = Get-Date -Format 'yyyyMMdd_HHmmss'
$bak = Join-Path (Get-Location) "outputs\RMS_live_adoption_$ts.bak"
if (Test-Path $bak) { throw "Backup already exists: $bak" }
sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "BACKUP DATABASE [RMS] TO DISK = N'$bak' WITH COPY_ONLY, CHECKSUM, DESCRIPTION = N'RMS pre-live adoption backup ($ts)';"
Get-Item $bak | Select-Object FullName, Length, CreationTime
sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$bak' WITH CHECKSUM;"
```

- **Expected output:** `BACKUP DATABASE successfully processed ...`, non-zero file size (`Length > 0`), and `The backup set on file 1 is valid.`
- **Failure / abort condition:** Non-zero exit code, missing/zero-byte file, or checksum verification error. **Abort immediately; do not proceed to Stage C.**

### Stage B — Stop Application Writes & Verify Zero Concurrent Sessions

1. Stop all running `RMS-BACKEND` / `dotnet` API host instances (and any scheduled jobs or frontend dev proxies sending writes).
2. Confirm no processes or external SQL sessions are connected to `RMS`:

```powershell
Get-Process -Name dotnet, RMS-BACKEND -ErrorAction SilentlyContinue
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -W -Q "SET NOCOUNT ON; SELECT session_id, login_name, host_name, program_name, status FROM sys.dm_exec_sessions WHERE database_id = DB_ID(N'RMS') AND session_id <> @@SPID;"
```

3. Record the pre-adoption row-count, checksum, sequence, and identity baseline:

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -W -Q "SET NOCOUNT ON;
SELECT 'EFHistory' AS K, ISNULL(CAST(OBJECT_ID(N'dbo.__EFMigrationsHistory') AS nvarchar(30)), 'NULL') AS V;
SELECT 'AuthSessions' AS Tbl, COUNT(*) AS Cnt, CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS Chk FROM dbo.AuthSessions
UNION ALL SELECT 'EmployeeLevels', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.EmployeeLevels
UNION ALL SELECT 'Employees', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Employees
UNION ALL SELECT 'LoginAttempts', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.LoginAttempts
UNION ALL SELECT 'MedicalDocuments', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.MedicalDocuments
UNION ALL SELECT 'RequestDecisionAudit', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.RequestDecisionAudit
UNION ALL SELECT 'Statuses', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Statuses
UNION ALL SELECT 'Transactions', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Transactions
UNION ALL SELECT 'TransactionTypes', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.TransactionTypes;
SELECT name, CAST(current_value AS bigint) AS CurVal FROM sys.sequences WHERE is_ms_shipped = 0 ORDER BY name;
SELECT IDENT_CURRENT(N'dbo.Statuses') AS StatusesIdent;"
```

- **Expected output:** Zero running `RMS-BACKEND` processes, zero external SQL sessions on `RMS`, and `EFHistory = NULL`.
- **Failure / abort condition:** Active write sessions remain connected, or `EFHistory` is not `NULL`. **Abort and investigate before modifying `RMS`.**

### Stage C — Run Hardened Baseline Adoption

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project RMS-BACKEND -- --apply-migrations --adopt-existing-baseline
```

- **Expected output:** Exit code `0`. SQL log shows `CREATE TABLE [__EFMigrationsHistory] ...` and one `INSERT INTO [__EFMigrationsHistory]` for `20261125205907_InitialRmsSchema` (`ProductVersion = 10.0.15`), with **no** `CREATE TABLE` DDL for application tables (`InitialRmsSchema.Up()` is not executed).
- **Failure / abort condition:** `Baseline adoption refused:` with structural diagnostics, or non-zero exit code. Because verification is read-only and history creation runs in a single transaction, `RMS` remains unmodified. **Stop, inspect diagnostics, and do not force-apply migrations.**

### Stage D — Verify Initial Baseline History Row

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -W -Q "SET NOCOUNT ON; SELECT MigrationId, ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;"
```

- **Expected output:** Exactly one row:
  - `20261125205907_InitialRmsSchema` | `10.0.15`
- **Failure / abort condition:** Missing row, unexpected migration ID, or more than one row. **Stop and execute Section 2 Recovery Plan if history is inconsistent.**

### Stage E — Apply Phase 2 Convergence Migration

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project RMS-BACKEND -- --apply-migrations
```

- **Expected output:** Exit code `0`. EF Core logs `Applying migration '20261126160943_ConvergeRmsSchema'.`, creates `IX_Employees_DepartmentID` and `IX_Employees_ManagerId`, no-ops safely on pre-existing `LoginAttempts` and `CK_RMS_Employees_EmploymentDate`, and records `20261126160943_ConvergeRmsSchema` (`10.0.15`).
- **Failure / abort condition:** Non-zero exit code or SQL exception. **Stop and follow Section 2 Recovery Plan.**

### Stage F — Verify Both Migration History Entries & No-Op Re-Run

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -W -Q "SET NOCOUNT ON; SELECT MigrationId, ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;"
dotnet run --project RMS-BACKEND -- --apply-migrations
```

- **Expected output:**
  - Two rows in `dbo.__EFMigrationsHistory`:
    1. `20261125205907_InitialRmsSchema` | `10.0.15`
    2. `20261126160943_ConvergeRmsSchema` | `10.0.15`
  - Second `--apply-migrations` logs `No migrations were applied. The database is already up to date.` and exits `0`.
- **Failure / abort condition:** Missing migration row or pending migrations still reported.

### Stage G — Verify Converged Schema, Data Preservation, Constraints & Triggers

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -W -Q "SET NOCOUNT ON;
SELECT 'AuthSessions' AS Tbl, COUNT(*) AS Cnt, CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS Chk FROM dbo.AuthSessions
UNION ALL SELECT 'EmployeeLevels', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.EmployeeLevels
UNION ALL SELECT 'Employees', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Employees
UNION ALL SELECT 'LoginAttempts', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.LoginAttempts
UNION ALL SELECT 'MedicalDocuments', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.MedicalDocuments
UNION ALL SELECT 'RequestDecisionAudit', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.RequestDecisionAudit
UNION ALL SELECT 'Statuses', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Statuses
UNION ALL SELECT 'Transactions', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.Transactions
UNION ALL SELECT 'TransactionTypes', COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM dbo.TransactionTypes;
SELECT name, CAST(current_value AS bigint) AS CurVal FROM sys.sequences WHERE is_ms_shipped = 0 ORDER BY name;
SELECT IDENT_CURRENT(N'dbo.Statuses') AS StatusesIdent;
SELECT 'DisabledOrUntrustedChecks' AS Metric, COUNT(*) AS Cnt FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT 'DisabledTriggers', COUNT(*) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT 'TotalChecks', COUNT(*) FROM sys.check_constraints
UNION ALL SELECT 'TotalTriggers', COUNT(*) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT 'ConvergedEmpIndexes', COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId');"
```

- **Expected output:**
  - All 9 table counts and checksums match Stage B identically.
  - Sequence `current_value` and `Statuses` `IDENT_CURRENT` match Stage B identically.
  - `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 2`.
- **Failure / abort condition:** Any row/checksum discrepancy, untrusted check constraint, disabled trigger, or missing index. **Do not reopen writes; execute Section 2 Recovery Plan.**

### Stage H — Run Application Smoke Tests

1. Start the backend normally (`dotnet run --project RMS-BACKEND`) and confirm clean startup with zero EF/SQL exceptions.
2. Verify core read paths (authentication login/me, employee listing, leave balances, transaction history) against the converged database without introducing unwanted test data.
3. Confirm the full isolated automated suites remain green (`dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj` and `npm test` in `FrontEnd/`).

### Stage I — Reopen Application Access

1. Re-enable normal user/frontend access once Stages G and H pass cleanly.
2. Archive the verified backup file (`outputs/RMS_live_adoption_*.bak`) and command transcripts in the change record.

---

## 2. Recovery Plan (Backup-Restore Rollback Procedure)

Because both `20261125205907_InitialRmsSchema` and `20261126160943_ConvergeRmsSchema` are intentionally **non-reversible** (`Down()` throws `NotSupportedException`), rollback **must** use verified backup restoration rather than `dotnet ef database update 0`.

### Handling Failures by Stage

- **Failure during Stage C (Baseline Adoption):** `RmsSchemaVerifier.VerifyBaselineAsync` is read-only and `__EFMigrationsHistory` creation/insert executes in one transaction. Confirm `OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL`; no restore is needed unless external changes occurred.
- **Failure during Stage E (Convergence Migration):** Keep the application stopped. Inspect the exact SQL error and `dbo.__EFMigrationsHistory`. Because `ConvergeRmsSchema` uses guarded idempotent SQL, either resolve the root environmental cause and re-run `--apply-migrations` OR execute the full backup restore below to return cleanly to the pre-adoption state.

### Backup Restoration Steps (Emergency Rollback Only)

1. **Stop all application instances** and confirm zero `RMS-BACKEND` processes are running so no concurrent writes occur during restore.
2. **Validate the backup file before touching `RMS`:**
   ```powershell
   sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'<verified-backup-path>' WITH CHECKSUM;"
   ```
   Abort if `RESTORE VERIFYONLY` fails; locate an earlier verified backup instead.
3. **Restore over `RMS` cleanly in single-user mode:**
   ```powershell
   sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "
   ALTER DATABASE [RMS] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
   RESTORE DATABASE [RMS] FROM DISK = N'<verified-backup-path>' WITH REPLACE, RECOVERY;
   ALTER DATABASE [RMS] SET MULTI_USER;"
   ```
4. **Verify the restored `RMS` database:**
   - Confirm `OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U')` is `NULL`.
   - Re-run the Stage B count/checksum/sequence/identity query and confirm 100% parity with the pre-adoption snapshot.
   - Confirm `DisabledOrUntrustedChecks = 0` and `DisabledTriggers = 0`.
5. **Reopen the application:** Start `RMS-BACKEND`, confirm clean startup and smoke-test core read endpoints, and log the rollback outcome before scheduling any retry.
