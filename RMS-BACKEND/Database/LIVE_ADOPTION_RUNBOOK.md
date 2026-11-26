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

1. **Any active application SQL session:** One or more user sessions referencing `RMS` (active requests via `sys.dm_exec_requests`, idle/active sessions in `RMS` database context via `sys.sysprocesses`, or sessions holding locks on `RMS` via `sys.dm_tran_locks`) remain connected excluding `@@SPID`, or any `RMS-BACKEND` host / RMS background worker / RMS write job process is still running.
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
2. Stop all running `RMS-BACKEND` API host instances, known RMS background workers/schedulers, and any RMS frontend development proxy (`vite` / dev server) sending writes to `RMS`.
3. Inspect running processes using **exact executable and command-line patterns** (`Win32_Process`), distinguishing:
   - **Blockers:** `RMS-BACKEND Host`, `Known RMS Worker / Scheduler`, and `Known RMS Frontend Dev Proxy`.
   - **Non-blocking (informational only):** Unrelated PowerShell, Node.js, `.NET`, build/test/EF CLI (`dotnet build`, `dotnet test`, `dotnet restore`, `dotnet ef`, MSBuild, VBCSCompiler, testhost), and IDE/editor helper processes—even if their working directory or arguments reference the repository path.
   - **Fail-closed safety rule:** If `Win32_Process` enumeration fails, access is denied, or `ExecutablePath`/`CommandLine` metadata cannot be inspected for any candidate process, Stage A **aborts immediately**. Never treat an incomplete process scan as zero RMS blockers.

```powershell
$repoRoot    = "C:\Users\basil\Downloads\RMS\RMS"
$backendRoot = Join-Path $repoRoot "RMS-BACKEND"
$frontRoot   = Join-Path $repoRoot "FrontEnd"

try {
    $allProcs = Get-CimInstance -ClassName Win32_Process -ErrorAction Stop
}
catch {
    throw "ABORT (FAIL CLOSED): Win32_Process enumeration failed ($($_.Exception.Message)). Do NOT assume zero RMS writers; run from an elevated Administrator PowerShell session and retry Stage A."
}

$watchedExeNames = @('RMS-BACKEND.exe', 'dotnet.exe', 'node.exe', 'pwsh.exe', 'powershell.exe')
$candidates = @($allProcs | Where-Object {
    $_.ProcessId -ne $PID -and (
        $_.Name -in $watchedExeNames -or
        $_.Name -match '(?i)^RMS[-_.]?(Backend|Worker|Scheduler|Job|Sync)\.exe$'
    )
})

$rmsBlockers   = @()
$uninspectable = @()
$nonBlocking   = @()

foreach ($proc in $candidates) {
    $name = [string]$proc.Name
    $exe  = [string]$proc.ExecutablePath
    $cmd  = [string]$proc.CommandLine

    # Fail closed if OS privilege boundaries hide executable/command-line metadata
    if ([string]::IsNullOrWhiteSpace($exe) -or [string]::IsNullOrWhiteSpace($cmd)) {
        $uninspectable += [PSCustomObject]@{
            ProcessId      = $proc.ProcessId
            Name           = $name
            ExecutablePath = if ($exe) { $exe } else { '<ACCESS_DENIED_OR_EMPTY>' }
            CommandLine    = if ($cmd) { $cmd } else { '<ACCESS_DENIED_OR_EMPTY>' }
        }
        continue
    }

    # 1. Explicitly exclude non-writing build, test, EF CLI, and IDE tooling processes
    $isBuildTestEfOrIde =
        ($name -ieq 'dotnet.exe' -and (
            $cmd -match '(?i)\bdotnet(\.exe)?"?\s+(build|test|restore|ef|msbuild|vstest|format|tool|clean|pack|publish|nuget)\b' -or
            $cmd -match '(?i)(MSBuild\.dll|VBCSCompiler\.dll|testhost(\.dll|\.exe)?|vstest\.console\.dll|OmniSharp|Microsoft\.CodeAnalysis\.LanguageServer)'
        )) -or
        ($name -ieq 'node.exe' -and (
            $cmd -match '(?i)(tsserver\.js|eslint|prettier|vitest|jest|playwright|tsc(\.js)?|vscode|language-server)'
        ))

    if ($isBuildTestEfOrIde) {
        $nonBlocking += [PSCustomObject]@{
            ProcessId      = $proc.ProcessId
            Name           = $name
            Category       = 'Build / Test / EF CLI / IDE Tooling (Non-Blocking)'
            ExecutablePath = $exe
        }
        continue
    }

    # 2. Exact classification of RMS application writers (BLOCKERS)
    $isRmsBackendHost =
        ($name -ieq 'RMS-BACKEND.exe') -or
        ($name -ieq 'dotnet.exe' -and (
            $cmd -match '(?i)(^|\s|"|\\)RMS-BACKEND\.dll("|\s|$)' -or
            ($cmd -match '(?i)\bdotnet(\.exe)?"?\s+(run|watch)\b' -and $cmd -match '(?i)(--project\s+"?[^"]*RMS-BACKEND|RMS-BACKEND\.csproj)')
        ))

    $isRmsWorkerOrScheduler =
        ($name -match '(?i)^RMS[-_.]?(Worker|Scheduler|Job|Sync)\.exe$') -or
        ($name -ieq 'dotnet.exe' -and $cmd -match '(?i)(^|\s|"|\\)RMS[-_.]?(Worker|Scheduler|Job|Sync)\.dll("|\s|$)') -or
        ($name -in @('pwsh.exe', 'powershell.exe') -and $cmd -match '(?i)\bRMS[-_.]?(Worker|Scheduler|Job|Sync)\.ps1\b')

    $isRmsFrontendDevProxy =
        ($name -ieq 'node.exe' -and
         $cmd -like "*$frontRoot*" -and
         $cmd -match '(?i)(vite(\.js)?|webpack-dev-server|react-scripts\s+start|next\s+dev|ng\s+serve|npm-cli\.js["\s]+run\s+dev)')

    if ($isRmsBackendHost) {
        $rmsBlockers += [PSCustomObject]@{
            ProcessId      = $proc.ProcessId
            Name           = $name
            Category       = 'RMS-BACKEND Host (BLOCKER)'
            ExecutablePath = $exe
            CommandLine    = $cmd
        }
    }
    elseif ($isRmsWorkerOrScheduler) {
        $rmsBlockers += [PSCustomObject]@{
            ProcessId      = $proc.ProcessId
            Name           = $name
            Category       = 'Known RMS Worker / Scheduler (BLOCKER)'
            ExecutablePath = $exe
            CommandLine    = $cmd
        }
    }
    elseif ($isRmsFrontendDevProxy) {
        $rmsBlockers += [PSCustomObject]@{
            ProcessId      = $proc.ProcessId
            Name           = $name
            Category       = 'Known RMS Frontend Dev Proxy (BLOCKER)'
            ExecutablePath = $exe
            CommandLine    = $cmd
        }
    }
    else {
        $nonBlocking += [PSCustomObject]@{
            ProcessId      = $proc.ProcessId
            Name           = $name
            Category       = "Unrelated $name Process (Non-Blocking)"
            ExecutablePath = $exe
        }
    }
}

Write-Host "=== RMS Application Writer Blockers (MUST BE 0) ==="
$rmsBlockers | Format-Table -AutoSize
Write-Host "RMS blocker count: $($rmsBlockers.Count)"

Write-Host "=== Uninspectable Candidate Processes (MUST BE 0 - Fail Closed) ==="
$uninspectable | Format-Table -AutoSize
Write-Host "Uninspectable count: $($uninspectable.Count)"

Write-Host "=== Non-Blocking Processes (Informational Only - NOT RMS Blockers) ==="
$nonBlocking | Format-Table ProcessId, Name, Category, ExecutablePath -AutoSize

if ($uninspectable.Count -gt 0) {
    throw "ABORT (FAIL CLOSED): Could not inspect ExecutablePath/CommandLine for $($uninspectable.Count) process(es). Re-run from an elevated Administrator PowerShell session; never treat an incomplete process scan as zero RMS blockers."
}
if ($rmsBlockers.Count -gt 0) {
    throw "ABORT: $($rmsBlockers.Count) RMS application writer process(es) are still running. Stop all listed blockers and re-run Stage A."
}
```

- **Expected output:** `RMS blocker count: 0` and `Uninspectable count: 0`. Unrelated PowerShell, Node.js, `.NET`, build/test/EF CLI, and IDE tooling processes are listed separately as non-blocking informational output only.
- **Abort condition:** Any `RMS-BACKEND Host`, `Known RMS Worker / Scheduler`, or `Known RMS Frontend Dev Proxy` process remains running, **or** process enumeration/metadata inspection fails (`Uninspectable count > 0`). **Abort before Stage B.**

### Stage B — Verify Zero Active Application SQL Sessions

Confirm no external user SQL sessions are attached to `RMS`. The query runs from `master` (so the diagnostic connection never attaches to `RMS`) and combines three detection sources rather than relying on `sys.dm_exec_requests` alone or `sys.dm_exec_sessions.database_id`:

1. **Active requests executing against `RMS`:** `sys.dm_exec_requests.database_id = DB_ID(N'RMS')`.
2. **Idle or active sessions whose current database context is `RMS`:** `sys.sysprocesses.dbid = DB_ID(N'RMS')` *(Note: `sys.sysprocesses` is a deprecated SQL Server compatibility view used intentionally here for cross-version detection of idle session database context without referencing `sys.dm_exec_sessions.database_id`.)*
3. **Sessions holding any locks on `RMS` (including idle connections holding shared database locks):** `sys.dm_tran_locks.resource_database_id = DB_ID(N'RMS')`.
4. **User-session filter:** Joined to `sys.dm_exec_sessions` with `s.is_user_process = 1 AND s.session_id <> @@SPID` to capture all external user sessions while excluding SQL Server internal system threads and the current diagnostic connection.

```powershell
sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -W -Q "
SET NOCOUNT ON;
DECLARE @TargetDbId int = DB_ID(N'RMS');

;WITH TargetSessions AS (
    -- 1. Active requests executing against RMS
    SELECT r.session_id, N'ActiveRequest' AS DetectionSource
    FROM sys.dm_exec_requests AS r
    WHERE r.database_id = @TargetDbId

    UNION

    -- 2. Idle or active sessions whose current database context is RMS
    --    (sys.sysprocesses is a deprecated compatibility view used intentionally
    --     to detect idle session database context across SQL Server versions.)
    SELECT p.spid AS session_id, N'CurrentDbContext' AS DetectionSource
    FROM sys.sysprocesses AS p
    WHERE p.dbid = @TargetDbId

    UNION

    -- 3. Sessions holding any locks (e.g. shared database or object locks) on RMS
    SELECT l.request_session_id AS session_id, N'HeldLock' AS DetectionSource
    FROM sys.dm_tran_locks AS l
    WHERE l.resource_database_id = @TargetDbId
)
SELECT
    s.session_id,
    s.login_name,
    s.host_name,
    s.program_name,
    s.status,
    s.last_request_end_time,
    STRING_AGG(ts.DetectionSource, N', ') WITHIN GROUP (ORDER BY ts.DetectionSource) AS DetectionSources
FROM TargetSessions AS ts
INNER JOIN sys.dm_exec_sessions AS s
    ON s.session_id = ts.session_id
WHERE s.is_user_process = 1
  AND s.session_id <> @@SPID
GROUP BY
    s.session_id,
    s.login_name,
    s.host_name,
    s.program_name,
    s.status,
    s.last_request_end_time
ORDER BY s.session_id;"
```

#### Idle-Session Detection Validation Procedure (Read-Only Probe)

Before trusting a zero-row result during a live change window, validate that the detector actively catches idle `RMS` sessions:

1. Open an idle read-only SQL connection to `RMS` (with `Pooling=false` so closing immediately ends the session, and execute `SELECT DB_NAME();` so both current database context and shared database locks are established).
2. Run the Stage B session-detection query from a separate connection to `master`.
3. Confirm the idle `RMS` session is returned (`status = sleeping`, `DetectionSources` containing `CurrentDbContext, HeldLock`).
4. Close and dispose the idle connection.
5. Re-run the Stage B session-detection query from `master` and confirm **zero** external `RMS` sessions remain.

```powershell
$idleConn = New-Object System.Data.SqlClient.SqlConnection(
    "Server=(localdb)\MSSQLLocalDB;Database=RMS;Integrated Security=True;Pooling=false;Application Name=RMS_IdleProbe_Validation;")
try {
    $idleConn.Open()
    $cmd = $idleConn.CreateCommand()
    $cmd.CommandText = "SELECT DB_NAME();"
    $null = $cmd.ExecuteScalar()
    # Run Stage B master query here -> MUST return RMS_IdleProbe_Validation (status = sleeping)
}
finally {
    if ($idleConn.State -ne 'Closed') { $idleConn.Close() }
    $idleConn.Dispose()
}
# Re-run Stage B master query here -> MUST return 0 rows
```

- **Expected output:** Zero rows returned after closing the validation probe.
- **Abort condition:** **Any active or idle external user SQL session** is listed. Identify and terminate the source client/service cleanly and re-run Stage B until zero rows are returned. **Do not proceed to Stage C while any external session exists.**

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

Take a **brand-new** backup of the quiesced `RMS` database immediately prior to adoption, then copy it to a **real, operator-configured independent backup destination outside the project directory**:

- **Preferred independent storage targets:**
  1. An **external physical drive** (e.g., mounted USB/external SSD such as `E:\RMS_Backups`), or
  2. **Network backup storage** (e.g., a dedicated UNC share such as `\\backup-host\RMS_Backups`).
- **Important storage-independence rule:** A separate folder—or even a separate drive letter/partition—on the **same physical disk** as the repository and LocalDB data files is **not** equivalent to independent physical storage (a single physical disk failure, controller fault, or local volume corruption destroys both copies together). The script below verifies that the configured path is not a placeholder, resides outside the project directory, and checks physical disk independence (`DiskNumber`) for local drive letters (failing closed unless an operator explicitly approves a documented override).

```powershell
$bakTs = Get-Date -Format 'yyyyMMdd_HHmmss'
$primaryBak = Join-Path (Get-Location) "outputs\RMS_live_adoption_$bakTs.bak"

# REQUIRED: Replace the placeholder below with a REAL backup destination OUTSIDE the project directory.
# Prefer an external physical drive (e.g. "E:\RMS_Backups") or network backup storage (e.g. "\\backup-host\RMS_Backups").
$externalDir = "<REQUIRED_EXTERNAL_OR_NETWORK_BACKUP_DIR>"
# Keep $false so a folder or partition on the same physical disk is rejected automatically.
# Only set $true with explicit documented risk acceptance if no external drive or network share is available.
$AllowSamePhysicalDiskOverride = $false

if ([string]::IsNullOrWhiteSpace($externalDir) -or $externalDir -match '^<.*>$') {
    throw "ABORT: Configure `$externalDir with a real external physical drive (e.g. E:\RMS_Backups) or network backup share (e.g. \\backup-host\RMS_Backups) before proceeding."
}
if (-not (Test-Path -LiteralPath $externalDir -PathType Container)) {
    throw "ABORT: Configured external backup directory does not exist or is not reachable: '$externalDir'. Mount the external drive or connect network storage before proceeding."
}

$repoRoot = (Get-Location).Path.TrimEnd('\')
$resolvedExternal = (Resolve-Path -LiteralPath $externalDir).Path.TrimEnd('\')
if ($resolvedExternal.StartsWith($repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT: External backup path ($resolvedExternal) must be OUTSIDE the project directory ($repoRoot)."
}

# Verify physical storage independence (UNC network storage vs. local drive DiskNumber check)
if ($resolvedExternal.StartsWith('\\')) {
    Write-Host "Storage check: Network backup destination detected ($resolvedExternal)." -ForegroundColor Green
}
else {
    $repoDriveLetter = ([System.IO.Path]::GetPathRoot($repoRoot)).TrimEnd(':\')
    $extDriveLetter  = ([System.IO.Path]::GetPathRoot($resolvedExternal)).TrimEnd(':\')
    try {
        $repoDisk = (Get-Partition -DriveLetter $repoDriveLetter -ErrorAction Stop).DiskNumber
        $extDisk  = (Get-Partition -DriveLetter $extDriveLetter -ErrorAction Stop).DiskNumber
        if ($repoDisk -eq $extDisk) {
            $msg = "Destination '$resolvedExternal' (Drive ${extDriveLetter}:) is on the SAME physical disk (Disk $extDisk) as the project/database volume (Drive ${repoDriveLetter}:). A separate folder or partition on the same physical disk is NOT equivalent to independent physical storage."
            if (-not $AllowSamePhysicalDiskOverride) {
                throw "ABORT: $msg Configure an external physical drive or network backup share, or document explicit risk acceptance before overriding."
            }
            Write-Warning "OVERRIDE ENABLED: $msg"
        }
        else {
            Write-Host "Storage check: Separate physical disk confirmed (Repo Disk=$repoDisk, Backup Disk=$extDisk)." -ForegroundColor Green
        }
    }
    catch {
        if ($_.Exception.Message -like 'ABORT:*') { throw }
        Write-Warning "Could not query physical DiskNumber via Get-Partition ($($_.Exception.Message)). Confirm manually that '$resolvedExternal' resides on an external physical drive or independent storage."
    }
}

$secondaryBak = Join-Path $resolvedExternal "RMS_live_adoption_$bakTs.bak"
if ((Test-Path -LiteralPath $primaryBak) -or (Test-Path -LiteralPath $secondaryBak)) {
    throw "Backup target already exists. Generate a new timestamp."
}

$sqlPrimaryBak = $primaryBak.Replace("'", "''")
sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "BACKUP DATABASE [RMS] TO DISK = N'$sqlPrimaryBak' WITH COPY_ONLY, CHECKSUM, STATS = 10, DESCRIPTION = N'RMS fresh post-quiesce pre-live adoption backup ($bakTs)';"
if ($LASTEXITCODE -ne 0) { throw "BACKUP DATABASE failed with exit code $LASTEXITCODE." }

Copy-Item -LiteralPath $primaryBak -Destination $secondaryBak -ErrorAction Stop

$hPrimary   = (Get-FileHash -LiteralPath $primaryBak -Algorithm SHA256).Hash
$hSecondary = (Get-FileHash -LiteralPath $secondaryBak -Algorithm SHA256).Hash
Get-Item -LiteralPath $primaryBak, $secondaryBak | Select-Object FullName, Length, CreationTime
Write-Output "Primary SHA256:   $hPrimary"
Write-Output "Secondary SHA256: $hSecondary"
if ($hPrimary -ne $hSecondary) {
    throw "ABORT: SHA-256 mismatch between primary and off-project backup copies!"
}
```

- **Expected output:**
  - Storage independence check passes (`Separate physical disk confirmed` or `Network backup destination detected`).
  - `BACKUP DATABASE successfully processed ...` with exit code `0`.
  - Both `$primaryBak` and `$secondaryBak` exist with identical non-zero `Length` and identical `SHA256` hashes.
  - `$secondaryBak` resides strictly outside `C:\Users\basil\Downloads\RMS\RMS` on independent external or network storage.
- **Abort condition:** Unconfigured placeholder path, unreachable external directory, `$secondaryBak` inside the project directory, destination on the same physical disk (without explicit documented override), non-zero `sqlcmd` exit code, missing or zero-byte file, copy error, or SHA-256 mismatch. **Abort immediately; do not proceed to Stage E or Stage F.**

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
- **Unconditional `finally` database-state inspection on `master`:** Once recovery begins, the `finally` block **always** inspects `sys.databases` for `[RMS]` from `master`—regardless of whether intermediate flags were set. Whenever `state_desc = 'ONLINE'` and `user_access_desc` is `SINGLE_USER` or `RESTRICTED_USER`, it attempts `ALTER DATABASE [RMS] SET MULTI_USER;` unconditionally.
- **Explicit non-`ONLINE` failure handling:** If `RMS` is left in `RESTORING`, `RECOVERY_PENDING`, or `SUSPECT`, the script **never** claims recovery succeeded, keeps maintenance mode enabled, explicitly instructs the operator **not** to start `RMS-BACKEND`, and prints full SQL state, session, and restore-history diagnostics with concrete next recovery steps.

1. **Confirm maintenance mode is active** and run the Stage A narrow process check to confirm zero `RMS-BACKEND` hosts or RMS workers are running.
2. **Execute the hardened `try` / `catch` / `finally` restore script** (all commands connect to `master`; point `$BackupPath` to the verified fresh Stage D backup—`$primaryBak`, or `$secondaryBak` if primary media failed):

```powershell
$ServerInstance = "(localdb)\MSSQLLocalDB"
$DatabaseName   = "RMS"
# Point to the verified fresh Stage D backup ($primaryBak) or independent off-project copy ($secondaryBak).
# NEVER use the earlier Phase 3 test backup (RMS_pre_live_adoption_20261126_191403.bak) unless explicitly authorized after data-loss review.
$BackupPath     = "<path-to-verified-fresh-RMS_live_adoption_backup.bak>"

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

$restoreSucceeded = $false
try {
    # 2. Enter SINGLE_USER mode (connection stays on master)
    Write-Host "[2/4] Switching [$DatabaseName] to SINGLE_USER WITH ROLLBACK IMMEDIATE..."
    $suOut = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;" 2>&1
    if ($LASTEXITCODE -ne 0) {
        $suOut | ForEach-Object { Write-Host $_ }
        throw "Failed to set [$DatabaseName] to SINGLE_USER (exit code $LASTEXITCODE)."
    }

    # 3. Restore database with CHECKSUM and full RECOVERY (connection stays on master)
    Write-Host "[3/4] Restoring [$DatabaseName] from '$BackupPath'..."
    $restoreOut = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE DATABASE [$DatabaseName] FROM DISK = N'$sqlBackupPath' WITH REPLACE, RECOVERY, CHECKSUM, STATS = 10;" 2>&1
    $restoreOut | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) {
        throw "RESTORE DATABASE failed with exit code $LASTEXITCODE."
    }

    $restoreSucceeded = $true
    Write-Host "[4/4] RESTORE DATABASE WITH RECOVERY completed."
}
catch {
    Write-Host ""
    Write-Host "================ RECOVERY FAILURE DIAGNOSTICS ================" -ForegroundColor Red
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "BackupPath: $BackupPath"
    Write-Host "RestoreSucceeded: $restoreSucceeded"

    Write-Host "--- Current sys.databases state (queried from master) ---"
    sqlcmd -S $ServerInstance -d master -E -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc, is_read_only FROM sys.databases WHERE name = N'$DatabaseName';"

    Write-Host "--- External user sessions referencing [$DatabaseName] ---"
    sqlcmd -S $ServerInstance -d master -E -W -Q "
SET NOCOUNT ON;
DECLARE @TargetDbId int = DB_ID(N'$DatabaseName');
;WITH TargetSessions AS (
    SELECT r.session_id, N'ActiveRequest' AS DetectionSource FROM sys.dm_exec_requests AS r WHERE r.database_id = @TargetDbId
    UNION
    SELECT p.spid AS session_id, N'CurrentDbContext' AS DetectionSource FROM sys.sysprocesses AS p WHERE p.dbid = @TargetDbId
    UNION
    SELECT l.request_session_id AS session_id, N'HeldLock' AS DetectionSource FROM sys.dm_tran_locks AS l WHERE l.resource_database_id = @TargetDbId
)
SELECT s.session_id, s.login_name, s.host_name, s.program_name, s.status,
       STRING_AGG(ts.DetectionSource, N', ') WITHIN GROUP (ORDER BY ts.DetectionSource) AS DetectionSources
FROM TargetSessions AS ts
INNER JOIN sys.dm_exec_sessions AS s ON s.session_id = ts.session_id
WHERE s.is_user_process = 1 AND s.session_id <> @@SPID
GROUP BY s.session_id, s.login_name, s.host_name, s.program_name, s.status
ORDER BY s.session_id;"

    Write-Host "--- Recent restore history (msdb) ---"
    sqlcmd -S $ServerInstance -d master -E -W -Q "SET NOCOUNT ON; SELECT TOP 5 restore_date, destination_database_name, restore_type, replace, recovery FROM msdb.dbo.restorehistory WHERE destination_database_name = N'$DatabaseName' ORDER BY restore_date DESC;"

    Write-Host "==============================================================" -ForegroundColor Red
    throw
}
finally {
    # ALWAYS inspect [$DatabaseName] state from master once recovery has begun (no flag gating).
    Write-Host "[finally] Inspecting [$DatabaseName] state from master..."
    $stateLines = sqlcmd -S $ServerInstance -d master -E -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $dbState = ($stateLines | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
    Write-Host "[finally] Observed database state: $dbState"

    if ($dbState -like "ONLINE|*") {
        if ($dbState -in @("ONLINE|SINGLE_USER", "ONLINE|RESTRICTED_USER")) {
            Write-Host "[finally] [$DatabaseName] is $dbState; attempting ALTER DATABASE [$DatabaseName] SET MULTI_USER from master..."
            $muOut = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET MULTI_USER;" 2>&1
            if ($LASTEXITCODE -ne 0) {
                Write-Error "[finally] CRITICAL: Failed to return [$DatabaseName] from $dbState to MULTI_USER (exit code $LASTEXITCODE). Keep maintenance mode ENABLED, do NOT start RMS-BACKEND, and escalate to DBA."
                $muOut | ForEach-Object { Write-Host $_ }
            } else {
                Write-Host "[finally] [$DatabaseName] access mode restored to ONLINE | MULTI_USER." -ForegroundColor Green
            }
        } else {
            Write-Host "[finally] [$DatabaseName] is ONLINE | MULTI_USER." -ForegroundColor Green
        }
    }
    elseif ($dbState -match '^(RESTORING|RECOVERY_PENDING|SUSPECT)\|') {
        Write-Host ""
        Write-Host "================ CRITICAL: RECOVERY NOT COMPLETE ================" -ForegroundColor Red
        Write-Host "[$DatabaseName] is currently in state '$dbState' - recovery did NOT succeed." -ForegroundColor Red
        Write-Host "Required operator actions:" -ForegroundColor Yellow
        Write-Host "  1. Keep maintenance mode ENABLED. Do NOT start RMS-BACKEND."
        Write-Host "  2. Do NOT run 'dotnet ef database update 0' or 'ALTER DATABASE SET MULTI_USER' while non-ONLINE."
        Write-Host "  3. Inspect the SQL Server error log and verify disk space / file permissions on LocalDB data files."
        Write-Host "  4. Re-run this recovery procedure from master using the verified second independent off-project backup copy (`$secondaryBak)."
        Write-Host "  5. If state_desc is RECOVERY_PENDING or SUSPECT after retrying with `$secondaryBak, escalate to a DBA before taking any further action."
        Write-Host "=================================================================" -ForegroundColor Red
    }
    else {
        Write-Error "[finally] CRITICAL: Unexpected or unavailable database state '$dbState' for [$DatabaseName]. Recovery did NOT succeed. Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
    }

    Write-Host "[finally] Final database status (queried from master):"
    sqlcmd -S $ServerInstance -d master -E -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc, is_read_only FROM sys.databases WHERE name = N'$DatabaseName';"
}
```

3. **Verify the restored `RMS` database:**
   - Confirm `state_desc = ONLINE` and `user_access_desc = MULTI_USER`.
   - Confirm `OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U')` is `NULL`.
   - Re-run the Stage C metadata/count/checksum/sequence/identity query and confirm 100% parity with the pre-adoption snapshot (`$preLog`).
   - Confirm `DisabledOrUntrustedChecks = 0` and `DisabledTriggers = 0`.
4. **Reopen the application:** Start `RMS-BACKEND`, confirm clean startup and smoke-test core read endpoints, exit maintenance mode, and log the rollback outcome and root cause before scheduling any retry.
