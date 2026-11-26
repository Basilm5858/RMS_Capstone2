# RMS — Live Database EF Core Adoption Runbook & Recovery Plan

This runbook governs the one-time EF Core baseline adoption and Phase 2 schema convergence for the primary `RMS` database on `(localdb)\MSSQLLocalDB`.

- **Target repository & branch:** `C:\Users\basil\Downloads\RMS\RMS` on `codex/rms-schema-convergence`
- **Migration chain:**
  1. `20261125205907_InitialRmsSchema` (adopted without executing `Up()`)
  2. `20261126160943_ConvergeRmsSchema` (applied forward via `--apply-migrations`)
- **Non-negotiable safety invariants:**
  - **Never** execute `dotnet ef database update 0`, `EnsureCreated()`, or `EnsureDeleted()` against `RMS`.
  - **Never** proceed to adoption without a **fresh, post-quiesce, checksum-verified** backup and a **verified second independent copy outside the project directory**.

---

## Backup Distinction: Phase 3 Test Artifact vs. Mandatory Live Backup

| Backup Artifact | Purpose | Status for Live Adoption |
| --- | --- | --- |
| **Existing Phase 3 preflight/test backup**<br>`outputs/RMS_pre_live_adoption_20261126_191403.bak`<br>(`COPY_ONLY, CHECKSUM`, `6,511,104` bytes, verified `2026-11-26` via `RESTORE VERIFYONLY` + disposable restore/adoption/convergence drill) | Historical dry-run and preflight drill artifact proving that the adoption and convergence chain succeeds on a restored copy of `RMS`. | **TEST ARTIFACT ONLY — DO NOT USE AS THE LIVE RECOVERY BACKUP.** Any database activity after `2026-11-26 19:14:03` is missing from this file. |
| **Fresh live-adoption backup (Primary + Independent Off-Project Copy)**<br>`outputs\RMS_live_adoption_<YYYYMMDD_HHMMSS>.bak`<br>**and**<br>`<ExternalBackupRoot>\RMS_live_adoption_<YYYYMMDD_HHMMSS>.bak` | Authoritative point-in-time recovery set created **after** maintenance mode / write quiesce and zero-session verification, immediately before Stage F. | **MANDATORY FOR LIVE ADOPTION.** Both copies must exist, match by SHA-256 hash, and pass `RESTORE VERIFYONLY WITH CHECKSUM` before Stage F begins. |

---

## Explicit Abort Conditions (Mandatory Stop Gates)

Abort the live adoption immediately and keep maintenance mode active (do **not** proceed to Stage F or Stage H, and do **not** reopen application writes if `RMS` was modified) if **any** of the following conditions occurs:

1. **Any active application SQL session:** One or more non-`@@SPID` sessions remain connected to `RMS` in `sys.dm_exec_sessions`, or any `RMS-BACKEND` / `dotnet` write host process or write job is still running.
2. **Backup verification failure:** `BACKUP DATABASE` exits non-zero, either backup file is missing or zero bytes, SHA-256 hash comparison between the primary and off-project copies fails, or `RESTORE VERIFYONLY WITH CHECKSUM` fails on either copy.
3. **Baseline verifier errors:** Stage F (`--apply-migrations --adopt-existing-baseline`) returns `Baseline adoption refused:` with structural diagnostics, any `RmsSchemaVerifier` error, or a non-zero exit code.
4. **Unexpected schema changes:**
   - Pre-adoption `dbo.__EFMigrationsHistory` already exists (`EFHistory <> NULL`), or pre-adoption table/constraint/trigger/index counts deviate from the expected baseline (`TotalChecks = 13`, `TotalTriggers = 5`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `ConvergedEmpIndexes = 0`).
   - Post-adoption schema contains unexpected DDL changes beyond `dbo.__EFMigrationsHistory`, `IX_Employees_DepartmentID`, and `IX_Employees_ManagerId`, or any check constraint becomes disabled/untrusted or any trigger becomes disabled.
5. **Missing or unverified recovery backup:** Either the fresh post-quiesce primary backup or the second independent off-project backup copy is missing, has not passed `RESTORE VERIFYONLY WITH CHECKSUM` in the current change window, or the operator attempts to rely only on the earlier Phase 3 test backup (`RMS_pre_live_adoption_20261126_191403.bak`).

---

## 1. Live Adoption Runbook (Stages A–L)

Execute all commands from the repository root (`C:\Users\basil\Downloads\RMS\RMS`) on the approved branch (`codex/rms-schema-convergence`) with `ASPNETCORE_ENVIRONMENT=Development`.

### Stage A — Enable Maintenance Mode & Stop All Application Write Processes

1. Enable maintenance mode (block incoming user/API writes at the reverse proxy, frontend gateway, or host configuration) and announce the maintenance window.
2. Stop all running `RMS-BACKEND` / `dotnet` API host instances, background workers, scheduled tasks, and any frontend dev proxies sending writes to `RMS`.
3. Confirm zero application host processes remain active:

```powershell
Get-Process -Name dotnet, RMS-BACKEND -ErrorAction SilentlyContinue
```

- **Expected output:** No `RMS-BACKEND` or application `dotnet` host processes returned.
- **Abort condition:** Any application write process cannot be stopped or immediately restarts. **Abort before Stage B.**

### Stage B — Verify Zero Active Application SQL Sessions

Confirm no external SQL connections are attached to `RMS` (the `sqlcmd` probe itself connects to `master` so it does not hold a session on `RMS`):

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -W -Q "
SET NOCOUNT ON;
SELECT
    s.session_id,
    s.login_name,
    s.host_name,
    s.program_name,
    s.status,
    s.last_request_end_time
FROM sys.dm_exec_sessions AS s
WHERE s.database_id = DB_ID(N'RMS')
  AND s.is_user_process = 1
  AND s.session_id <> @@SPID
ORDER BY s.session_id;"
```

- **Expected output:** Zero rows returned.
- **Abort condition:** **Any active application SQL session** is listed. Identify and terminate the source client/service cleanly and re-run Stage B until zero rows are returned. **Do not proceed to Stage C while any active session exists.**

### Stage C — Capture Final Pre-Adoption Database Metadata & Data State

With all writes quiesced and zero active sessions confirmed, capture the immutable pre-adoption metadata, schema fingerprint, row counts, checksums, sequences, and identity values, and save the transcript to a timestamped log:

```powershell
$runTs = Get-Date -Format 'yyyyMMdd_HHmmss'
$preLog = Join-Path (Get-Location) "outputs\RMS_pre_adoption_state_$runTs.txt"

sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -W -Q "
SET NOCOUNT ON;
SELECT 'CapturedUtc' AS K, CONVERT(nvarchar(30), SYSUTCDATETIME(), 126) AS V
UNION ALL SELECT 'DatabaseState', state_desc FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT 'UserAccess', user_access_desc FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT 'EFHistory', ISNULL(CAST(OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') AS nvarchar(30)), 'NULL');

SELECT 'UserTables' AS Metric, COUNT(*) AS Cnt FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT 'DisabledOrUntrustedChecks', COUNT(*) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT 'DisabledTriggers', COUNT(*) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT 'TotalChecks', COUNT(*) FROM sys.check_constraints
UNION ALL SELECT 'TotalTriggers', COUNT(*) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT 'ConvergedEmpIndexes', COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId');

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
SELECT IDENT_CURRENT(N'dbo.Statuses') AS StatusesIdent;" | Tee-Object -FilePath $preLog
```

- **Expected output:**
  - `DatabaseState = ONLINE`, `UserAccess = MULTI_USER`, `EFHistory = NULL`.
  - `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 0`.
  - Complete row counts, table checksums, sequence `current_value`, and `StatusesIdent` saved to `$preLog`.
- **Abort condition:** `EFHistory` is not `NULL`, `DatabaseState <> ONLINE`, any disabled/untrusted check constraint or disabled trigger exists, or unexpected schema counts/objects appear. **Abort and investigate before taking the backup or running adoption.**

### Stage D — Create a Fresh `COPY_ONLY, CHECKSUM` Backup & Independent Off-Project Copy

Take a **brand-new** backup of the quiesced `RMS` database immediately prior to adoption, then copy it to a **second independent location outside the project directory—preferably on separate physical, removable, or network storage** (for example, `D:\RMS_Backups` or `\\backup-host\RMS_Backups`).

```powershell
$bakTs = Get-Date -Format 'yyyyMMdd_HHmmss'
$primaryBak = Join-Path (Get-Location) "outputs\RMS_live_adoption_$bakTs.bak"

# REQUIRED: Point $externalDir to a path OUTSIDE C:\Users\basil\Downloads\RMS\RMS,
# preferably on a separate drive or network share (e.g. "D:\RMS_Backups").
$externalDir = "D:\RMS_Backups"
if (-not (Test-Path $externalDir)) {
    throw "External backup directory does not exist: $externalDir. Mount separate storage or configure a valid off-project backup directory before proceeding."
}

$repoRoot = (Get-Location).Path.TrimEnd('\')
$resolvedExternal = (Resolve-Path $externalDir).Path.TrimEnd('\')
if ($resolvedExternal.StartsWith($repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT: External backup path ($resolvedExternal) must be OUTSIDE the project directory ($repoRoot)."
}

$secondaryBak = Join-Path $resolvedExternal "RMS_live_adoption_$bakTs.bak"
if ((Test-Path $primaryBak) -or (Test-Path $secondaryBak)) {
    throw "Backup target already exists. Generate a new timestamp."
}

sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "BACKUP DATABASE [RMS] TO DISK = N'$primaryBak' WITH COPY_ONLY, CHECKSUM, STATS = 10, DESCRIPTION = N'RMS fresh post-quiesce pre-live adoption backup ($bakTs)';"
if ($LASTEXITCODE -ne 0) { throw "BACKUP DATABASE failed with exit code $LASTEXITCODE." }

Copy-Item -Path $primaryBak -Destination $secondaryBak -ErrorAction Stop

$hPrimary   = (Get-FileHash -Path $primaryBak -Algorithm SHA256).Hash
$hSecondary = (Get-FileHash -Path $secondaryBak -Algorithm SHA256).Hash
Get-Item $primaryBak, $secondaryBak | Select-Object FullName, Length, CreationTime
Write-Output "Primary SHA256:   $hPrimary"
Write-Output "Secondary SHA256: $hSecondary"
if ($hPrimary -ne $hSecondary) {
    throw "ABORT: SHA-256 mismatch between primary and off-project backup copies!"
}
```

- **Expected output:**
  - `BACKUP DATABASE successfully processed ...` with exit code `0`.
  - Both `$primaryBak` and `$secondaryBak` exist with identical non-zero `Length` and identical `SHA256` hashes.
  - `$secondaryBak` resides strictly outside `C:\Users\basil\Downloads\RMS\RMS` (preferably on separate storage).
- **Abort condition:** Non-zero `sqlcmd` exit code, missing or zero-byte file, `$secondaryBak` inside the project directory, copy error, or SHA-256 mismatch. **Abort immediately; do not proceed to Stage E or Stage F.**

### Stage E — Verify Both Fresh Backups with `RESTORE VERIFYONLY WITH CHECKSUM`

Verify the integrity of **both** the primary fresh backup and the independent off-project copy before executing any database modification:

```powershell
foreach ($candidate in @($primaryBak, $secondaryBak)) {
    Write-Output "Verifying backup: $candidate"
    sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$candidate' WITH CHECKSUM;"
    if ($LASTEXITCODE -ne 0) {
        throw "ABORT: RESTORE VERIFYONLY WITH CHECKSUM failed for $candidate (exit code $LASTEXITCODE)."
    }
}
```

Re-confirm zero active SQL sessions on `RMS` (Stage B query) if any delay occurred during backup transfer.

- **Expected output:** `The backup set on file 1 is valid.` for **both** `$primaryBak` and `$secondaryBak`, exit code `0`.
- **Abort condition:** Any verification error, checksum error, or missing verification on either copy. **Abort immediately; do not proceed to Stage F.**

### Stage F — Run Hardened Baseline Adoption

*(Proceed ONLY after Stages A, B, C, D, and E have all passed without error.)*

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project RMS-BACKEND -- --apply-migrations --adopt-existing-baseline
```

- **Expected output:** Exit code `0`. SQL log shows `CREATE TABLE [__EFMigrationsHistory] ...` and one `INSERT INTO [__EFMigrationsHistory]` for `20261125205907_InitialRmsSchema` (`ProductVersion = 10.0.15`), with **no** `CREATE TABLE` DDL for application tables (`InitialRmsSchema.Up()` is not executed).
- **Abort condition:** `Baseline adoption refused:` with structural diagnostics, any baseline verifier error, or non-zero exit code. Because `RmsSchemaVerifier.VerifyBaselineAsync` is read-only and history creation runs in a single transaction, `RMS` remains unmodified. **Stop, inspect diagnostics, and do not force-apply migrations.**

### Stage G — Verify Initial Baseline History Row

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -W -Q "SET NOCOUNT ON; SELECT MigrationId, ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;"
```

- **Expected output:** Exactly one row:
  - `20261125205907_InitialRmsSchema` | `10.0.15`
- **Abort condition:** Missing row, unexpected migration ID, or more than one row. **Stop and execute Section 2 Recovery Plan if history is inconsistent.**

### Stage H — Apply Phase 2 Convergence Migration

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project RMS-BACKEND -- --apply-migrations
```

- **Expected output:** Exit code `0`. EF Core logs `Applying migration '20261126160943_ConvergeRmsSchema'.`, creates `IX_Employees_DepartmentID` and `IX_Employees_ManagerId`, no-ops safely on pre-existing `LoginAttempts` and `CK_RMS_Employees_EmploymentDate`, and records `20261126160943_ConvergeRmsSchema` (`10.0.15`).
- **Abort condition:** Non-zero exit code or SQL exception. **Keep maintenance mode enabled, inspect diagnostics, and follow Section 2 Recovery Plan.**

### Stage I — Verify Both Migration History Entries & No-Op Re-Run

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -W -Q "SET NOCOUNT ON; SELECT MigrationId, ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;"
dotnet run --project RMS-BACKEND -- --apply-migrations
```

- **Expected output:**
  - Exactly two rows in `dbo.__EFMigrationsHistory`:
    1. `20261125205907_InitialRmsSchema` | `10.0.15`
    2. `20261126160943_ConvergeRmsSchema` | `10.0.15`
  - Second `--apply-migrations` logs `No migrations were applied. The database is already up to date.` and exits `0`.
- **Abort condition:** Missing/extra migration rows or pending migrations still reported. **Do not reopen writes; investigate or execute Section 2 Recovery Plan.**

### Stage J — Verify Converged Schema, Data Preservation, Constraints & Triggers

```powershell
$postLog = Join-Path (Get-Location) "outputs\RMS_post_adoption_state_$runTs.txt"

sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -W -Q "
SET NOCOUNT ON;
SELECT 'UserTables' AS Metric, COUNT(*) AS Cnt FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT 'DisabledOrUntrustedChecks', COUNT(*) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT 'DisabledTriggers', COUNT(*) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT 'TotalChecks', COUNT(*) FROM sys.check_constraints
UNION ALL SELECT 'TotalTriggers', COUNT(*) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT 'ConvergedEmpIndexes', COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId');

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
SELECT IDENT_CURRENT(N'dbo.Statuses') AS StatusesIdent;" | Tee-Object -FilePath $postLog
```

- **Expected output:**
  - All 9 table counts and checksums match Stage C (`$preLog`) identically.
  - Sequence `current_value` and `Statuses` `IDENT_CURRENT` match Stage C identically.
  - `UserTables` increased by exactly `1` (only `dbo.__EFMigrationsHistory`).
  - `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 2`.
- **Abort condition:** Any row/checksum discrepancy, unexpected table/schema change, untrusted check constraint, disabled trigger, or missing index. **Do not reopen writes; execute Section 2 Recovery Plan.**

### Stage K — Run Application Smoke Tests

1. Start the backend normally (`dotnet run --project RMS-BACKEND`) while keeping external user traffic in maintenance mode, and confirm clean startup with zero EF/SQL exceptions.
2. Verify core read paths (authentication login/me, employee listing, leave balances, transaction history) against the converged database without introducing unwanted test data.
3. Confirm the full isolated automated suites remain green (`dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj` and `npm test` in `FrontEnd/`).

### Stage L — Exit Maintenance Mode & Archive Evidence

1. Disable maintenance mode and reopen normal user/frontend access only after Stages J and K pass cleanly.
2. Archive both verified backup paths (`$primaryBak` and `$secondaryBak`), their SHA-256 hashes, `$preLog`, `$postLog`, and command transcripts in the change record.

---

## 2. Recovery Plan (Hardened Backup-Restore Rollback Procedure)

Because both `20261125205907_InitialRmsSchema` and `20261126160943_ConvergeRmsSchema` are intentionally **non-reversible** (`Down()` throws `NotSupportedException`), rollback **must** use verified backup restoration.

> **PROHIBITED:** Never run `dotnet ef database update 0`, `EnsureCreated()`, or `EnsureDeleted()` against `RMS`.

### Handling Failures by Stage

- **Failure during Stages A–E (Pre-Adoption):** `RMS` has not been modified. Resolve the blocking condition (active sessions, storage/backup failure, unexpected schema state) and restart from Stage A.
- **Failure during Stage F (Baseline Adoption):** `RmsSchemaVerifier.VerifyBaselineAsync` is read-only and `__EFMigrationsHistory` creation/insert executes in a single transaction. Confirm `OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NULL`; no restore is needed unless external changes occurred.
- **Failure during Stage H (Convergence Migration) or Stage J (Post-Adoption Verification):** Keep maintenance mode enabled and application writes stopped. Inspect the exact SQL error and `dbo.__EFMigrationsHistory`. Either fix a clean environmental issue and re-run idempotent `--apply-migrations` OR execute the hardened PowerShell restore procedure below to return cleanly to the exact Stage D pre-adoption state.

### Hardened PowerShell Recovery Procedure (Emergency Rollback Only)

This procedure guarantees:
- **Pre-restore abort gate:** If the recovery backup is missing or fails `RESTORE VERIFYONLY WITH CHECKSUM`, the script aborts **before** altering `RMS` into `SINGLE_USER`.
- **Guaranteed `MULTI_USER` cleanup (`try` / `catch` / `finally`):** Even if `RESTORE DATABASE` fails midway, the `finally` block checks database state and returns `RMS` to `MULTI_USER` whenever `RMS` is `ONLINE`, while printing clear diagnostics if SQL Server left `RMS` in `RESTORING` / `RECOVERY_PENDING` / `SUSPECT` so the operator knows the exact next action (e.g., retry using the second independent off-project backup `$secondaryBak`).

1. **Confirm maintenance mode is active** and zero `RMS-BACKEND` / `dotnet` write processes are running.
2. **Execute the hardened `try` / `catch` / `finally` restore script** (pointing `$BackupPath` to the verified fresh Stage D backup—`$primaryBak`, or `$secondaryBak` if primary media failed):

```powershell
$ServerInstance = "(localdb)\MSSQLLocalDB"
$DatabaseName   = "RMS"
# Point to the verified fresh Stage D backup ($primaryBak) or independent off-project copy ($secondaryBak).
# NEVER use the earlier Phase 3 test backup (RMS_pre_live_adoption_20261126_191403.bak) unless explicitly authorized after data-loss review.
$BackupPath     = "<path-to-verified-fresh-RMS_live_adoption_backup.bak>"

$singleUserEntered = $false
$restoreSucceeded  = $false

# 1. Pre-flight abort gate: verify backup file exists and passes CHECKSUM BEFORE touching RMS
if ([string]::IsNullOrWhiteSpace($BackupPath) -or -not (Test-Path -LiteralPath $BackupPath)) {
    throw "RECOVERY ABORTED: Recovery backup file not found at '$BackupPath'. RMS was NOT modified. Locate the verified off-project backup copy and retry."
}
if ((Get-Item -LiteralPath $BackupPath).Length -le 0) {
    throw "RECOVERY ABORTED: Recovery backup file '$BackupPath' is 0 bytes. RMS was NOT modified."
}
$sqlBackupPath = $BackupPath.Replace("'", "''")

Write-Host "[1/4] Verifying backup integrity with CHECKSUM before touching [$DatabaseName]..."
$verifyOut = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$sqlBackupPath' WITH CHECKSUM;" 2>&1
if ($LASTEXITCODE -ne 0) {
    Write-Error "RECOVERY ABORTED: RESTORE VERIFYONLY WITH CHECKSUM failed (exit code $LASTEXITCODE). [$DatabaseName] was NOT altered."
    $verifyOut | ForEach-Object { Write-Host $_ }
    throw "Backup verification failed. Retry using the second independent off-project backup copy."
}
$verifyOut | ForEach-Object { Write-Host $_ }

try {
    # 2. Enter SINGLE_USER mode
    Write-Host "[2/4] Switching [$DatabaseName] to SINGLE_USER WITH ROLLBACK IMMEDIATE..."
    $suOut = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;" 2>&1
    if ($LASTEXITCODE -ne 0) {
        $suOut | ForEach-Object { Write-Host $_ }
        throw "Failed to set [$DatabaseName] to SINGLE_USER (exit code $LASTEXITCODE)."
    }
    $singleUserEntered = $true

    # 3. Restore database with CHECKSUM and full RECOVERY
    Write-Host "[3/4] Restoring [$DatabaseName] from '$BackupPath'..."
    $restoreOut = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE DATABASE [$DatabaseName] FROM DISK = N'$sqlBackupPath' WITH REPLACE, RECOVERY, CHECKSUM, STATS = 10;" 2>&1
    $restoreOut | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) {
        throw "RESTORE DATABASE failed with exit code $LASTEXITCODE."
    }

    $restoreSucceeded = $true
    Write-Host "[4/4] RESTORE DATABASE succeeded."
}
catch {
    Write-Host ""
    Write-Host "================ RECOVERY FAILURE DIAGNOSTICS ================" -ForegroundColor Red
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "BackupPath: $BackupPath"
    Write-Host "SingleUserEntered: $singleUserEntered | RestoreSucceeded: $restoreSucceeded"

    Write-Host "--- Current sys.databases state ---"
    sqlcmd -S $ServerInstance -d master -E -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc, is_read_only FROM sys.databases WHERE name = N'$DatabaseName';"

    Write-Host "--- Active user sessions referencing [$DatabaseName] ---"
    sqlcmd -S $ServerInstance -d master -E -W -Q "SET NOCOUNT ON; SELECT session_id, login_name, host_name, program_name, status FROM sys.dm_exec_sessions WHERE database_id = DB_ID(N'$DatabaseName') AND is_user_process = 1 AND session_id <> @@SPID;"

    Write-Host "Operator guidance:" -ForegroundColor Yellow
    Write-Host "  1. Keep maintenance mode ENABLED; do NOT start RMS-BACKEND."
    Write-Host "  2. If state_desc is RESTORING or RECOVERY_PENDING, re-run this script with the verified second independent off-project backup copy."
    Write-Host "  3. Do NOT run 'dotnet ef database update 0'."
    Write-Host "==============================================================" -ForegroundColor Red
    throw
}
finally {
    # Always attempt to return RMS to MULTI_USER whenever the database is ONLINE
    if ($singleUserEntered -or $restoreSucceeded) {
        Write-Host "[finally] Checking [$DatabaseName] access mode to ensure MULTI_USER is restored..."
        $stateLines = sqlcmd -S $ServerInstance -d master -E -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
        $dbState = ($stateLines | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
        Write-Host "[finally] Observed database state before MULTI_USER check: $dbState"

        if ($dbState -like "ONLINE|*") {
            if ($dbState -ne "ONLINE|MULTI_USER") {
                $muOut = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET MULTI_USER;" 2>&1
                if ($LASTEXITCODE -ne 0) {
                    Write-Error "[finally] CRITICAL: Failed to return [$DatabaseName] to MULTI_USER (exit code $LASTEXITCODE). Manual DBA intervention required."
                    $muOut | ForEach-Object { Write-Host $_ }
                } else {
                    Write-Host "[finally] [$DatabaseName] returned cleanly to ONLINE | MULTI_USER." -ForegroundColor Green
                }
            } else {
                Write-Host "[finally] [$DatabaseName] is already ONLINE | MULTI_USER." -ForegroundColor Green
            }
        } else {
            Write-Warning "[finally] [$DatabaseName] state is '$dbState' (not ONLINE); ALTER DATABASE SET MULTI_USER cannot execute until a valid RESTORE DATABASE ... WITH RECOVERY completes. Retry using the verified off-project backup copy."
        }

        Write-Host "[finally] Final database status:"
        sqlcmd -S $ServerInstance -d master -E -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';"
    }
}
```

3. **Verify the restored `RMS` database:**
   - Confirm `state_desc = ONLINE` and `user_access_desc = MULTI_USER`.
   - Confirm `OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U')` is `NULL`.
   - Re-run the Stage C metadata/count/checksum/sequence/identity query and confirm 100% parity with the pre-adoption snapshot (`$preLog`).
   - Confirm `DisabledOrUntrustedChecks = 0` and `DisabledTriggers = 0`.
4. **Reopen the application:** Start `RMS-BACKEND`, confirm clean startup and smoke-test core read endpoints, exit maintenance mode, and log the rollback outcome and root cause before scheduling any retry.
