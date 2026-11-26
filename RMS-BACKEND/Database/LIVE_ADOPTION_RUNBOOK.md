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
5. **Missing or unverified recovery backup:** Either the fresh post-quiesce primary backup or the second independent off-project backup copy is missing, has not passed `RESTORE VERIFYONLY WITH CHECKSUM` in the current change window, fails Stage D physical backup independence verification (including shared physical disk with the repository or any RMS data/log file volume unless explicitly overridden with documented risk acceptance), or the operator attempts to rely only on the earlier Phase 3 test backup (`RMS_pre_live_adoption_20261126_191403.bak`).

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
            $cmd -match '(?i)(tsserver\.js|eslint|prettier|vitest|jest|playwright|tsc(\.js)?|vscode|language-server|--test\b|\bvite(\.js)?"?\s+build\b)'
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
            ($cmd -match '(?i)\bdotnet(\.exe)?"?\s+(run|watch)\b' -and $cmd -match '(?i)((--project|-p)\s+"?[^"]*RMS-BACKEND|RMS-BACKEND\.csproj)')
        ))

    $isRmsWorkerOrScheduler =
        ($name -match '(?i)^RMS[-_.]?(Worker|Scheduler|Job|Sync)\.exe$') -or
        ($name -ieq 'dotnet.exe' -and (
            $cmd -match '(?i)(^|\s|"|\\)RMS[-_.]?(Worker|Scheduler|Job|Sync)\.dll("|\s|$)' -or
            ($cmd -match '(?i)\bdotnet(\.exe)?"?\s+(run|watch)\b' -and $cmd -match '(?i)RMS[-_.]?(Worker|Scheduler|Job|Sync)')
        )) -or
        ($name -in @('pwsh.exe', 'powershell.exe') -and $cmd -match '(?i)\bRMS[-_.]?(Worker|Scheduler|Job|Sync)\.ps1\b')

    # FrontEnd/package.json runs "dev": "vite" and "preview": "vite preview" (spawning node_modules\vite\bin\vite.js).
    # Note: Win32_Process does not expose working directory, so a dev server launched with a relative path
    # that omits "$frontRoot" may not match automatically; see the mandatory manual check below.
    $isRmsFrontendDevProxy =
        ($name -ieq 'node.exe' -and
         $cmd -like "*$frontRoot*" -and
         $cmd -notmatch '(?i)\bvite(\.js)?"?\s+build\b' -and
         $cmd -match '(?i)(vite[\\/]bin[\\/]vite\.js|\bvite(\.js)?\b|npm-cli\.js["\s]+run\s+(dev|preview))')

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

- **Manual frontend / port verification (required because `Win32_Process` does not expose working directory):** Because `FrontEnd/package.json` launches Vite (`"dev": "vite"`, `"preview": "vite preview"`), a dev server started with a relative command line may not include `C:\Users\basil\Downloads\RMS\RMS\FrontEnd` in `CommandLine`. Automatic command-line matching is therefore **not** exhaustive for frontend dev servers. Before leaving Stage A, manually inspect listening Vite/API ports (`5173`, `4173`, `5000`, `5001`, `7000`-range backend ports) and any remaining `node.exe` processes (`Get-NetTCPConnection -State Listen -LocalPort 5173,4173 -ErrorAction SilentlyContinue`) to confirm no RMS frontend dev server or proxy is active.
- **Expected output:** `RMS blocker count: 0`, `Uninspectable count: 0`, and manual port review confirms zero RMS frontend dev proxies. Unrelated PowerShell, Node.js, `.NET`, build/test/EF CLI, and IDE tooling processes are listed separately as non-blocking informational output only.
- **Abort condition:** Any `RMS-BACKEND Host`, `Known RMS Worker / Scheduler`, or `Known RMS Frontend Dev Proxy` process remains running, **or** process enumeration/metadata inspection fails (`Uninspectable count > 0`). **Abort before Stage B.**

### Stage B — Verify Zero Active Application SQL Sessions

Confirm no external user SQL sessions are attached to `RMS`. The query runs from `master` (so the diagnostic connection never attaches to `RMS`) and combines three detection sources rather than relying on `sys.dm_exec_requests` alone or `sys.dm_exec_sessions.database_id`:

1. **Active requests executing against `RMS`:** `sys.dm_exec_requests.database_id = DB_ID(N'RMS')`.
2. **Idle or active sessions whose current database context is `RMS`:** `sys.sysprocesses.dbid = DB_ID(N'RMS')` *(Note: `sys.sysprocesses` is a deprecated SQL Server compatibility view used intentionally here for cross-version detection of idle session database context without referencing `sys.dm_exec_sessions.database_id`.)*
3. **Sessions holding any locks on `RMS` (including idle connections holding shared database locks):** `sys.dm_tran_locks.resource_database_id = DB_ID(N'RMS')`.
4. **User-session filter:** Joined to `sys.dm_exec_sessions` with `s.is_user_process = 1 AND s.session_id <> @@SPID` to capture all external user sessions while excluding SQL Server internal system threads and the current diagnostic connection.

```powershell
$sessionQuery = @"
SET NOCOUNT ON;
DECLARE @TargetDbId int = DB_ID(N'RMS');
IF @TargetDbId IS NULL
BEGIN
    RAISERROR(N'Database RMS was not found.', 16, 1);
    RETURN;
END;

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
ORDER BY s.session_id;
"@

$sessionOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -h -1 -W -Q $sessionQuery 2>&1
$sqlExit = $LASTEXITCODE
if ($sqlExit -ne 0) {
    $sessionOut | ForEach-Object { Write-Host $_ }
    throw "ABORT (FAIL CLOSED): Stage B session-detection sqlcmd failed (exit code $sqlExit). Do NOT treat a failed or permission-denied DMV query as zero RMS sessions."
}

$sessionRows = @($sessionOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($sessionRows.Count -gt 0) {
    Write-Host "Detected external RMS SQL session(s):" -ForegroundColor Red
    $sessionRows | ForEach-Object { Write-Host $_ }
    throw "ABORT: $($sessionRows.Count) external user SQL session(s) are still connected to RMS. Terminate the source client/service cleanly and re-run Stage B."
}
Write-Host "Stage B PASS: sqlcmd exited 0 and returned 0 external user SQL sessions on RMS." -ForegroundColor Green
```

#### Idle-Session Detection Validation Procedure (Read-Only Probe)

Before trusting a zero-row result during a live change window, validate that the detector actively catches idle `RMS` sessions:

1. Open an idle read-only SQL connection to `RMS` (with `Pooling=false` so closing immediately ends the session, and execute `SELECT DB_NAME();` so both current database context and shared database locks are established).
2. Run the Stage B session-detection query from a separate connection to `master` and verify `$LASTEXITCODE -eq 0`.
3. Confirm the idle `RMS` session is returned (`status = sleeping`, `DetectionSources` containing `CurrentDbContext, HeldLock`).
4. Close and dispose the idle connection.
5. Re-run the Stage B session-detection query from `master`, verify `$LASTEXITCODE -eq 0`, and confirm **zero** external `RMS` sessions remain.

```powershell
$idleConn = New-Object System.Data.SqlClient.SqlConnection(
    "Server=(localdb)\MSSQLLocalDB;Database=RMS;Integrated Security=True;Pooling=false;Application Name=RMS_IdleProbe_Validation;")
try {
    $idleConn.Open()
    $cmd = $idleConn.CreateCommand()
    $cmd.CommandText = "SELECT DB_NAME();"
    $null = $cmd.ExecuteScalar()

    $probeOpen = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -h -1 -W -Q $sessionQuery 2>&1
    $probeOpenExit = $LASTEXITCODE
    if ($probeOpenExit -ne 0) {
        $probeOpen | ForEach-Object { Write-Host $_ }
        throw "ABORT: Idle-session validation probe failed (exit code $probeOpenExit)."
    }
    $probeOpenRows = @($probeOpen | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
    if (-not ($probeOpenRows -match 'RMS_IdleProbe_Validation')) {
        throw "ABORT: Session detector failed to detect the open idle RMS_IdleProbe_Validation session."
    }
    Write-Host "Validation step 3 PASS: Idle RMS session detected:" -ForegroundColor Green
    $probeOpenRows | ForEach-Object { Write-Host $_ }
}
finally {
    if ($idleConn.State -ne 'Closed') { $idleConn.Close() }
    $idleConn.Dispose()
}

$probeClosed = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -h -1 -W -Q $sessionQuery 2>&1
$probeClosedExit = $LASTEXITCODE
if ($probeClosedExit -ne 0) {
    $probeClosed | ForEach-Object { Write-Host $_ }
    throw "ABORT: Post-close session verification failed (exit code $probeClosedExit)."
}
$probeClosedRows = @($probeClosed | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($probeClosedRows.Count -ne 0) {
    $probeClosedRows | ForEach-Object { Write-Host $_ }
    throw "ABORT: $($probeClosedRows.Count) external RMS session(s) remain after closing the idle probe."
}
Write-Host "Validation step 5 PASS: sqlcmd exited 0 and 0 external RMS sessions remain." -ForegroundColor Green
```

- **Expected output:** `sqlcmd` exits `0` and zero rows are returned after closing the validation probe.
- **Abort condition:** Non-zero `sqlcmd` exit code (e.g., DMV permission denied / `VIEW SERVER STATE` missing) **or** any active or idle external user SQL session is listed. Never interpret empty output from a failed `sqlcmd` call as zero sessions. **Do not proceed to Stage C until `sqlcmd` exits `0` with zero external sessions.**

### Stage C — Capture Final Pre-Adoption Database Metadata & Data State

With all writes quiesced and zero active sessions confirmed, capture the immutable pre-adoption metadata, schema fingerprint, row counts, checksums, sequences, and identity values. Capture the full `sqlcmd` output first, immediately verify `$LASTEXITCODE -eq 0` and presence of every required result set, and **only then** write the accepted baseline log:

```powershell
$runTs = Get-Date -Format 'yyyyMMdd_HHmmss'
$preLog = Join-Path (Get-Location) "outputs\RMS_pre_adoption_state_$runTs.txt"

$preQuery = @"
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
SELECT IDENT_CURRENT(N'dbo.Statuses') AS StatusesIdent;
"@

$preOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -W -Q $preQuery 2>&1
$sqlExit = $LASTEXITCODE
if ($sqlExit -ne 0) {
    $preOut | ForEach-Object { Write-Host $_ }
    throw "ABORT: Stage C pre-adoption snapshot sqlcmd failed (exit code $sqlExit). Baseline log was NOT written."
}

$preText = ($preOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
$requiredPreMarkers = @(
    'CapturedUtc', 'DatabaseState', 'UserAccess', 'EFHistory',
    'UserTables', 'DisabledOrUntrustedChecks', 'DisabledTriggers', 'TotalChecks', 'TotalTriggers', 'ConvergedEmpIndexes',
    'AuthSessions', 'EmployeeLevels', 'Employees', 'LoginAttempts', 'MedicalDocuments',
    'RequestDecisionAudit', 'Statuses', 'Transactions', 'TransactionTypes',
    'StatusesIdent'
)
$missingPre = @($requiredPreMarkers | Where-Object { $preText -notmatch [regex]::Escape($_) })
if ($missingPre.Count -gt 0) {
    Write-Host $preText
    throw "ABORT: Stage C pre-adoption snapshot is incomplete; missing required result-set marker(s): $($missingPre -join ', '). Baseline log was NOT written."
}

Set-Content -LiteralPath $preLog -Value $preText -Encoding UTF8
Write-Host $preText
Write-Host "Stage C PASS: Accepted pre-adoption snapshot written to $preLog" -ForegroundColor Green
```

- **Expected output:**
  - `sqlcmd` exits `0` and all required result-set markers are present before `$preLog` is written.
  - `DatabaseState = ONLINE`, `UserAccess = MULTI_USER`, `EFHistory = NULL`.
  - `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 0`.
  - Complete row counts, table checksums, sequence `current_value`, and `StatusesIdent` saved to `$preLog`.
- **Abort condition:** Non-zero `sqlcmd` exit code, missing result set, `EFHistory` is not `NULL`, `DatabaseState <> ONLINE`, any disabled/untrusted check constraint or disabled trigger exists, or unexpected schema counts/objects appear. **Abort and investigate before taking the backup or running adoption.**

### Stage D — Create a Fresh `COPY_ONLY, CHECKSUM` Backup & Independent Off-Project Copy

Take a **brand-new** backup of the quiesced `RMS` database immediately prior to adoption, then copy it to a **real, operator-configured independent backup destination outside the project directory**:

- **Preferred independent storage targets:**
  1. An **external physical drive** (e.g., mounted USB/external SSD such as `E:\RMS_Backups`), or
  2. **Network backup storage** (e.g., a dedicated UNC share on a separate host such as `\\backup-host\RMS_Backups`).
- **Fail-closed physical storage independence rules:**
  - A separate folder—or even a separate drive letter/partition—on the **same physical disk** as the repository **or any RMS database data/transaction-log file** is **not** equivalent to independent physical storage (a single physical disk failure, controller fault, or local volume corruption destroys both copies together).
  - Stage D first queries `sys.master_files` from `master` for `DB_ID(N'RMS')` to capture the exact `physical_name` of **every** RMS data (`ROWS`) and transaction-log (`LOG`) file, confirms every file path is available, maps each local file path to its hosting volume/drive letter, and resolves the physical `DiskNumber` via `Get-Partition` for **every** RMS database-file volume as well as the repository drive.
  - For **local drive destinations**, the script also resolves the backup destination's physical `DiskNumber` via `Get-Partition` and compares it against **both** the repository drive **and every RMS database data/log file volume**.
  - Stage D **aborts immediately (fail closed)** if **any** of the following occurs:
    - The `sys.master_files` query fails (`$LASTEXITCODE -ne 0`), returns zero files, or does not return both data (`ROWS`) and transaction-log (`LOG`) files.
    - Any RMS database file path is unavailable or inaccessible.
    - Any local file path (repository, RMS database file, or local backup destination) cannot be mapped to a physical volume/drive letter.
    - Any required `Get-Partition` / `DiskNumber` query fails or returns no physical `DiskNumber`.
    - The backup destination shares a physical disk with the repository drive or with **any** RMS database data/log file.
    - Physical storage independence cannot be established for any reason.
  - **Explicit risk-acceptance override (`$AllowSamePhysicalDiskOverride`):** Preserved solely for emergency cases where a shared physical disk has been positively identified and no external drive or network share is available. Setting `$AllowSamePhysicalDiskOverride = $true` **overrides the physical independence requirement**; it does **not** bypass unavailable database file paths, unmappable volumes, or failed `sys.master_files` / `Get-Partition` queries, and **must never be mistaken for a successful independent-backup verification** (the script emits a warning rather than a PASS status).
  - For **UNC network destinations**, a UNC path alone does **not** prove physical independence (for example, a loopback share such as `\\localhost\...` or `\\<this-host>\...` can point to the same local disk, or a remote host could also host active SQL data files). The script rejects local-host UNC paths and any UNC host already hosting an RMS database file, and requires explicit operator confirmation (`$ConfirmUncIsIndependentStorage = $true`) that the UNC share resides on physically separate network backup storage **and that the remote host does not store the database's active (or only active) data/log files**.

```powershell
$bakTs = Get-Date -Format 'yyyyMMdd_HHmmss'
$primaryBak = Join-Path (Get-Location) "outputs\RMS_live_adoption_$bakTs.bak"

# REQUIRED: Replace the placeholder below with a REAL backup destination OUTSIDE the project directory.
# Prefer an external physical drive (e.g. "E:\RMS_Backups") or network backup storage (e.g. "\\backup-host\RMS_Backups").
$externalDir = "<REQUIRED_EXTERNAL_OR_NETWORK_BACKUP_DIR>"

# For UNC destinations ONLY: set to $true ONLY after verifying the remote share resides on independent physical backup storage
# AND that the remote host does NOT store the RMS database's active (or only active) data/log files.
$ConfirmUncIsIndependentStorage = $false

# Keep $false so a folder or partition sharing a physical disk with the repository OR any RMS data/log file is rejected automatically.
# Setting $true EXPLICITLY OVERRIDES the physical independence requirement with documented risk acceptance;
# it NEVER constitutes a successful independent-backup verification and never bypasses failed metadata/disk queries.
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

# Helper: resolve physical DiskNumber(s) for a local drive letter via Get-Partition (fail closed on any error)
function Get-DrivePhysicalDiskNumbers {
    param(
        [Parameter(Mandatory = $true)][string]$DriveLetter,
        [Parameter(Mandatory = $true)][string]$Label
    )
    try {
        $parts = @(Get-Partition -DriveLetter $DriveLetter -ErrorAction Stop)
    }
    catch {
        throw "ABORT (FAIL CLOSED): Failed to query physical disk for $Label (Drive ${DriveLetter}:) via Get-Partition ($($_.Exception.Message)). Do NOT proceed without verified physical storage independence."
    }
    $diskNums = @($parts | Where-Object { $null -ne $_.DiskNumber } | Select-Object -ExpandProperty DiskNumber -Unique)
    if ($diskNums.Count -eq 0) {
        throw "ABORT (FAIL CLOSED): $Label (Drive ${DriveLetter}:) could not be mapped to a physical DiskNumber."
    }
    return $diskNums
}

# 1. Query sys.master_files from master to identify every physical data (ROWS) and log (LOG) file hosting RMS
$dbFilesQuery = @"
SET NOCOUNT ON;
DECLARE @DbId int = DB_ID(N'RMS');
IF @DbId IS NULL
BEGIN
    RAISERROR(N'Database RMS was not found in sys.master_files.', 16, 1);
    RETURN;
END;
SELECT type_desc + N'|' + physical_name
FROM sys.master_files
WHERE database_id = @DbId
ORDER BY file_id;
"@

$dbFilesOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -h -1 -W -Q $dbFilesQuery 2>&1
$dbFilesExit = $LASTEXITCODE
if ($dbFilesExit -ne 0) {
    $dbFilesOut | ForEach-Object { Write-Host $_ }
    throw "ABORT (FAIL CLOSED): Stage D sys.master_files query for DB_ID(N'RMS') failed (exit code $dbFilesExit). Cannot establish physical storage hosting RMS database files."
}

$dbFileRecords = @()
foreach ($rawLine in @($dbFilesOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })) {
    $parts = $rawLine -split '\|', 2
    if ($parts.Count -ne 2 -or [string]::IsNullOrWhiteSpace($parts[0]) -or [string]::IsNullOrWhiteSpace($parts[1])) {
        throw "ABORT (FAIL CLOSED): Unexpected sys.master_files output '$rawLine'. Cannot establish physical storage for RMS database files."
    }
    $fileType = $parts[0].Trim()
    $physPath = $parts[1].Trim()
    $normPath = $physPath -replace '^\\\\\?\\(?=[A-Za-z]:\\)', ''

    if (-not (Test-Path -LiteralPath $normPath -PathType Leaf)) {
        throw "ABORT (FAIL CLOSED): RMS database file path reported by sys.master_files is unavailable or inaccessible: '$physPath' ($fileType). Independence cannot be established."
    }

    if ($normPath.StartsWith('\\')) {
        $fileUncHost = ($normPath.TrimStart('\') -split '\\')[0]
        if ([string]::IsNullOrWhiteSpace($fileUncHost)) {
            throw "ABORT (FAIL CLOSED): Could not determine UNC host for RMS database file '$physPath' ($fileType). Independence cannot be established."
        }
        $dbFileRecords += [PSCustomObject]@{
            FileType     = $fileType
            PhysicalName = $physPath
            StorageKind  = 'UNC'
            DriveLetter  = $null
            UncHost      = $fileUncHost
            DiskNumbers  = @()
        }
    }
    else {
        $fileRoot = [System.IO.Path]::GetPathRoot($normPath)
        if ($fileRoot -notmatch '^[A-Za-z]:\\?$') {
            throw "ABORT (FAIL CLOSED): Local RMS database file path '$physPath' ($fileType) could not be mapped to a physical volume/drive letter (root='$fileRoot'). Independence cannot be established."
        }
        $fileDrive = $fileRoot.Substring(0, 1).ToUpperInvariant()
        $fileDisks = @(Get-DrivePhysicalDiskNumbers -DriveLetter $fileDrive -Label "RMS $fileType file '$physPath'")
        $dbFileRecords += [PSCustomObject]@{
            FileType     = $fileType
            PhysicalName = $physPath
            StorageKind  = 'Local'
            DriveLetter  = $fileDrive
            UncHost      = $null
            DiskNumbers  = $fileDisks
        }
    }
}

if ($dbFileRecords.Count -eq 0) {
    throw "ABORT (FAIL CLOSED): sys.master_files returned zero files for database RMS. Independence cannot be established."
}
if (-not ($dbFileRecords | Where-Object { $_.FileType -ieq 'ROWS' }) -or
    -not ($dbFileRecords | Where-Object { $_.FileType -ieq 'LOG' })) {
    throw "ABORT (FAIL CLOSED): sys.master_files for RMS did not return both data (ROWS) and transaction-log (LOG) files. Independence cannot be established."
}

Write-Host "Captured RMS database files and physical disk mapping (from sys.master_files):"
$dbFileRecords | Select-Object FileType, StorageKind, DriveLetter, @{ N = 'DiskNumbers'; E = { $_.DiskNumbers -join ',' } }, PhysicalName | Format-Table -AutoSize

# 2. Resolve repository drive physical DiskNumber(s) (fail closed on any error)
$repoRootPath = [System.IO.Path]::GetPathRoot($repoRoot)
if ($repoRootPath -notmatch '^[A-Za-z]:\\?$') {
    throw "ABORT (FAIL CLOSED): Could not resolve a standard local drive letter for repository path '$repoRoot' (root='$repoRootPath'). Cannot verify physical disk independence."
}
$repoDriveLetter = $repoRootPath.Substring(0, 1).ToUpperInvariant()
$repoDiskNums    = @(Get-DrivePhysicalDiskNumbers -DriveLetter $repoDriveLetter -Label "repository volume")

# 3. Fail-closed physical storage independence comparison against BOTH repository drive AND every RMS database data/log file
if ($resolvedExternal.StartsWith('\\')) {
    $uncHost = ($resolvedExternal.TrimStart('\') -split '\\')[0]
    if ([string]::IsNullOrWhiteSpace($uncHost) -or
        $uncHost -ieq 'localhost' -or
        $uncHost -eq '127.0.0.1' -or
        $uncHost -ieq $env:COMPUTERNAME) {
        throw "ABORT (FAIL CLOSED): UNC path '$resolvedExternal' points to local host '$uncHost' and does not provide independent backup storage."
    }

    $matchingDbUncFiles = @($dbFileRecords | Where-Object { $_.StorageKind -eq 'UNC' -and $_.UncHost -ieq $uncHost })
    if ($matchingDbUncFiles.Count -gt 0) {
        throw "ABORT (FAIL CLOSED): UNC backup host '$uncHost' also hosts active RMS database file(s): $(($matchingDbUncFiles.PhysicalName) -join '; '). The remote backup host must NOT store the database's active data/log files."
    }

    if (-not $ConfirmUncIsIndependentStorage) {
        throw "ABORT (FAIL CLOSED): UNC path '$resolvedExternal' is NOT automatic proof of physical independence. Verify that remote host '$uncHost' resides on independent backup storage and does NOT store the RMS database's active (or only active) data/log files, then set `$ConfirmUncIsIndependentStorage = `$true and re-run Stage D."
    }
    Write-Host "Storage check PASS: Operator confirmed UNC share '$resolvedExternal' (host '$uncHost') is independent backup storage and does NOT store RMS active data/log files." -ForegroundColor Green
}
else {
    $uncDbFiles = @($dbFileRecords | Where-Object { $_.StorageKind -eq 'UNC' })
    if ($uncDbFiles.Count -gt 0) {
        throw "ABORT (FAIL CLOSED): One or more RMS database files reside on UNC storage ($(($uncDbFiles.PhysicalName) -join '; ')) while the backup destination '$resolvedExternal' is a local path. Physical independence cannot be established automatically."
    }

    $extRootPath = [System.IO.Path]::GetPathRoot($resolvedExternal)
    if ($extRootPath -notmatch '^[A-Za-z]:\\?$') {
        throw "ABORT (FAIL CLOSED): Could not resolve a standard local drive letter for backup destination '$resolvedExternal' (root='$extRootPath'). Cannot verify physical disk independence."
    }
    $extDriveLetter = $extRootPath.Substring(0, 1).ToUpperInvariant()
    $extDiskNums    = @(Get-DrivePhysicalDiskNumbers -DriveLetter $extDriveLetter -Label "backup destination")

    $sharedRepoDisks = @($repoDiskNums | Where-Object { $_ -in $extDiskNums })
    $dbFileConflicts = @()
    foreach ($rec in $dbFileRecords) {
        $overlap = @($rec.DiskNumbers | Where-Object { $_ -in $extDiskNums })
        if ($overlap.Count -gt 0) {
            $dbFileConflicts += "$($rec.FileType) '$($rec.PhysicalName)' (Drive $($rec.DriveLetter):, Disk(s)=$($overlap -join ','))"
        }
    }

    if ($sharedRepoDisks.Count -gt 0 -or $dbFileConflicts.Count -gt 0) {
        $conflictReasons = @()
        if ($sharedRepoDisks.Count -gt 0) {
            $conflictReasons += "repository volume (Drive ${repoDriveLetter}:, shared Disk(s)=$($sharedRepoDisks -join ','))"
        }
        if ($dbFileConflicts.Count -gt 0) {
            $conflictReasons += "RMS database file(s): $($dbFileConflicts -join '; ')"
        }
        $msg = "Backup destination '$resolvedExternal' (Drive ${extDriveLetter}:, Disk(s)=$($extDiskNums -join ',')) shares physical disk(s) with $($conflictReasons -join ' AND '). A separate folder or partition on the same physical disk is NOT equivalent to independent physical storage."
        if (-not $AllowSamePhysicalDiskOverride) {
            throw "ABORT (FAIL CLOSED): $msg Mount an external physical drive or configure independent network backup storage, or explicitly set `$AllowSamePhysicalDiskOverride = `$true only with documented risk acceptance."
        }
        Write-Warning "EXPLICIT RISK-ACCEPTANCE OVERRIDE ACTIVE (PHYSICAL INDEPENDENCE NOT VERIFIED): $msg This override bypasses the physical backup independence requirement and must NEVER be mistaken for a successful independent-backup verification."
    }
    else {
        $dbSummary = ($dbFileRecords | ForEach-Object { "$($_.FileType):$($_.DriveLetter):[Disk=$($_.DiskNumbers -join ',')]" }) -join ', '
        Write-Host "Storage check PASS: Separate physical disk verified (Repo Drive ${repoDriveLetter}: Disk=$($repoDiskNums -join ','); RMS DB Files [$dbSummary]; Backup Drive ${extDriveLetter}: Disk=$($extDiskNums -join ','))." -ForegroundColor Green
    }
}

$secondaryBak = Join-Path $resolvedExternal "RMS_live_adoption_$bakTs.bak"
if ((Test-Path -LiteralPath $primaryBak) -or (Test-Path -LiteralPath $secondaryBak)) {
    throw "Backup target already exists. Generate a new timestamp."
}

$sqlPrimaryBak = $primaryBak.Replace("'", "''")
$bakOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "BACKUP DATABASE [RMS] TO DISK = N'$sqlPrimaryBak' WITH COPY_ONLY, CHECKSUM, STATS = 10, DESCRIPTION = N'RMS fresh post-quiesce pre-live adoption backup ($bakTs)';" 2>&1
$sqlExit = $LASTEXITCODE
$bakOut | ForEach-Object { Write-Host $_ }
if ($sqlExit -ne 0) {
    throw "ABORT: BACKUP DATABASE failed with exit code $sqlExit."
}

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
  - `sys.master_files` query exits `0` and lists every RMS data (`ROWS`) and transaction-log (`LOG`) file with its mapped volume and physical `DiskNumber`.
  - Storage independence check passes (`Storage check PASS: Separate physical disk verified` against both repository drive and every RMS data/log file volume, or operator-confirmed independent UNC storage that does not store RMS active data/log files). *(If `$AllowSamePhysicalDiskOverride = $true` was explicitly enabled, a risk-acceptance warning is printed instead—this is an override, NOT a verified independent backup.)*
  - `BACKUP DATABASE successfully processed ...` with `sqlcmd` exit code `0`.
  - Both `$primaryBak` and `$secondaryBak` exist with identical non-zero `Length` and identical `SHA256` hashes.
  - `$secondaryBak` resides strictly outside `C:\Users\basil\Downloads\RMS\RMS` on independent external or network storage.
- **Abort condition:** Unconfigured placeholder path, unreachable external directory, `$secondaryBak` inside the project directory, `sys.master_files` query failure or missing data/log files, any unavailable RMS database file path, any local path that cannot be mapped to a physical volume, any `Get-Partition` / `DiskNumber` query failure, local-host UNC share, UNC host matching an active RMS database file host, unconfirmed UNC share, destination sharing a physical disk with the repository drive or **any** RMS database data/log file (without explicit documented risk-acceptance override), non-zero `sqlcmd` exit code, missing or zero-byte file, copy error, or SHA-256 mismatch. **Abort immediately; do not proceed to Stage E or Stage F.**

### Stage E — Verify Both Fresh Backups with `RESTORE VERIFYONLY WITH CHECKSUM`

Verify the integrity of **both** the primary fresh backup and the independent off-project copy before executing any database modification:

```powershell
foreach ($candidate in @($primaryBak, $secondaryBak)) {
    Write-Host "Verifying backup: $candidate"
    $sqlCandidate = $candidate.Replace("'", "''")
    $verOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$sqlCandidate' WITH CHECKSUM;" 2>&1
    $sqlExit = $LASTEXITCODE
    $verOut | ForEach-Object { Write-Host $_ }
    if ($sqlExit -ne 0) {
        throw "ABORT: RESTORE VERIFYONLY WITH CHECKSUM failed for '$candidate' (exit code $sqlExit)."
    }
    $verText = ($verOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
    if ($verText -notmatch '(?i)is valid') {
        throw "ABORT: RESTORE VERIFYONLY output for '$candidate' did not confirm a valid backup set."
    }
}
Write-Host "Stage E PASS: Both fresh backup copies passed RESTORE VERIFYONLY WITH CHECKSUM." -ForegroundColor Green
```

Re-confirm zero active SQL sessions on `RMS` (Stage B query with `$LASTEXITCODE` check) if any delay occurred during backup transfer.

- **Expected output:** `The backup set on file 1 is valid.` for **both** `$primaryBak` and `$secondaryBak`, exit code `0`.
- **Abort condition:** Any non-zero `sqlcmd` exit code, verification error, checksum error, or missing verification on either copy. **Abort immediately; do not proceed to Stage F.**

### Stage F — Run Hardened Baseline Adoption

*(Proceed ONLY after Stages A, B, C, D, and E have all passed without error.)*

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project RMS-BACKEND -- --apply-migrations --adopt-existing-baseline
$adoptExit = $LASTEXITCODE
if ($adoptExit -ne 0) {
    throw "ABORT: Stage F baseline adoption failed (exit code $adoptExit). Inspect diagnostics above; do not force-apply migrations."
}
Write-Host "Stage F PASS: Baseline adoption exited 0." -ForegroundColor Green
```

- **Expected output:** Exit code `0`. SQL log shows `CREATE TABLE [__EFMigrationsHistory] ...` and one `INSERT INTO [__EFMigrationsHistory]` for `20261125205907_InitialRmsSchema` (`ProductVersion = 10.0.15`), with **no** `CREATE TABLE` DDL for application tables (`InitialRmsSchema.Up()` is not executed).
- **Abort condition:** `Baseline adoption refused:` with structural diagnostics, any baseline verifier error, or non-zero exit code. Because `RmsSchemaVerifier.VerifyBaselineAsync` is read-only and history creation runs in a single transaction, `RMS` remains unmodified. **Stop, inspect diagnostics, and do not force-apply migrations.**

### Stage G — Verify Initial Baseline History Row

```powershell
$histOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT MigrationId + '|' + ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;" 2>&1
$sqlExit = $LASTEXITCODE
$histOut | ForEach-Object { Write-Host $_ }
if ($sqlExit -ne 0) {
    throw "ABORT: Stage G migration-history verification sqlcmd failed (exit code $sqlExit)."
}
$histRows = @($histOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($histRows.Count -ne 1 -or $histRows[0] -ne '20261125205907_InitialRmsSchema|10.0.15') {
    throw "ABORT: Stage G expected exactly '20261125205907_InitialRmsSchema|10.0.15', got $($histRows.Count) row(s): $($histRows -join ', ')."
}
Write-Host "Stage G PASS: Initial baseline history row verified." -ForegroundColor Green
```

- **Expected output:** `sqlcmd` exits `0` and returns exactly one row:
  - `20261125205907_InitialRmsSchema|10.0.15`
- **Abort condition:** Non-zero `sqlcmd` exit code, missing row, unexpected migration ID, or more than one row. **Stop and execute Section 2 Recovery Plan if history is inconsistent.**

### Stage H — Apply Phase 2 Convergence Migration

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project RMS-BACKEND -- --apply-migrations
$convExit = $LASTEXITCODE
if ($convExit -ne 0) {
    throw "ABORT: Stage H convergence migration failed (exit code $convExit). Keep maintenance mode enabled and follow Section 2 Recovery Plan."
}
Write-Host "Stage H PASS: Convergence migration exited 0." -ForegroundColor Green
```

- **Expected output:** Exit code `0`. EF Core logs `Applying migration '20261126160943_ConvergeRmsSchema'.`, creates `IX_Employees_DepartmentID` and `IX_Employees_ManagerId`, no-ops safely on pre-existing `LoginAttempts` and `CK_RMS_Employees_EmploymentDate`, and records `20261126160943_ConvergeRmsSchema` (`10.0.15`).
- **Abort condition:** Non-zero exit code or SQL exception. **Keep maintenance mode enabled, inspect diagnostics, and follow Section 2 Recovery Plan.**

### Stage I — Verify Both Migration History Entries & No-Op Re-Run

```powershell
$histOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT MigrationId + '|' + ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;" 2>&1
$sqlExit = $LASTEXITCODE
$histOut | ForEach-Object { Write-Host $_ }
if ($sqlExit -ne 0) {
    throw "ABORT: Stage I migration-history verification sqlcmd failed (exit code $sqlExit)."
}
$histRows = @($histOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
$expectedHist = @(
    '20261125205907_InitialRmsSchema|10.0.15',
    '20261126160943_ConvergeRmsSchema|10.0.15'
)
if ($histRows.Count -ne 2 -or $histRows[0] -ne $expectedHist[0] -or $histRows[1] -ne $expectedHist[1]) {
    throw "ABORT: Stage I unexpected __EFMigrationsHistory rows: $($histRows -join ', ')."
}

dotnet run --project RMS-BACKEND -- --apply-migrations
$noopExit = $LASTEXITCODE
if ($noopExit -ne 0) {
    throw "ABORT: Stage I no-op --apply-migrations re-run failed (exit code $noopExit)."
}
Write-Host "Stage I PASS: Both migration rows and no-op re-run verified." -ForegroundColor Green
```

- **Expected output:**
  - `sqlcmd` exits `0` and returns exactly two rows in `dbo.__EFMigrationsHistory`:
    1. `20261125205907_InitialRmsSchema|10.0.15`
    2. `20261126160943_ConvergeRmsSchema|10.0.15`
  - Second `--apply-migrations` logs `No migrations were applied. The database is already up to date.` and exits `0`.
- **Abort condition:** Non-zero exit code, missing/extra migration rows, or pending migrations still reported. **Do not reopen writes; investigate or execute Section 2 Recovery Plan.**

### Stage J — Verify Converged Schema, Data Preservation, Constraints & Triggers

Capture the full `sqlcmd` output first, immediately verify `$LASTEXITCODE -eq 0` and presence of all required result sets, and **only then** write `$postLog`:

```powershell
$postLog = Join-Path (Get-Location) "outputs\RMS_post_adoption_state_$runTs.txt"

$postQuery = @"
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
SELECT IDENT_CURRENT(N'dbo.Statuses') AS StatusesIdent;
"@

$postOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -W -Q $postQuery 2>&1
$sqlExit = $LASTEXITCODE
if ($sqlExit -ne 0) {
    $postOut | ForEach-Object { Write-Host $_ }
    throw "ABORT: Stage J post-adoption verification sqlcmd failed (exit code $sqlExit). Post-adoption log was NOT written."
}

$postText = ($postOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
$requiredPostMarkers = @(
    'UserTables', 'DisabledOrUntrustedChecks', 'DisabledTriggers', 'TotalChecks', 'TotalTriggers', 'ConvergedEmpIndexes',
    'AuthSessions', 'EmployeeLevels', 'Employees', 'LoginAttempts', 'MedicalDocuments',
    'RequestDecisionAudit', 'Statuses', 'Transactions', 'TransactionTypes',
    'StatusesIdent'
)
$missingPost = @($requiredPostMarkers | Where-Object { $postText -notmatch [regex]::Escape($_) })
if ($missingPost.Count -gt 0) {
    Write-Host $postText
    throw "ABORT: Stage J post-adoption snapshot is incomplete; missing required result-set marker(s): $($missingPost -join ', '). Post-adoption log was NOT written."
}

Set-Content -LiteralPath $postLog -Value $postText -Encoding UTF8
Write-Host $postText
Write-Host "Stage J PASS: Accepted post-adoption snapshot written to $postLog" -ForegroundColor Green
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
$verifyExit = $LASTEXITCODE
$verifyOut | ForEach-Object { Write-Host $_ }
if ($verifyExit -ne 0) {
    Write-Error "RECOVERY ABORTED: RESTORE VERIFYONLY WITH CHECKSUM failed (exit code $verifyExit). [$DatabaseName] was NOT altered."
    throw "Backup verification failed. Retry using the second independent off-project backup copy."
}

$restoreSucceeded = $false
try {
    # 2. Enter SINGLE_USER mode (connection stays on master)
    Write-Host "[2/4] Switching [$DatabaseName] to SINGLE_USER WITH ROLLBACK IMMEDIATE..."
    $suOut = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;" 2>&1
    $suExit = $LASTEXITCODE
    if ($suExit -ne 0) {
        $suOut | ForEach-Object { Write-Host $_ }
        throw "Failed to set [$DatabaseName] to SINGLE_USER (exit code $suExit)."
    }

    # 3. Restore database with CHECKSUM and full RECOVERY (connection stays on master)
    Write-Host "[3/4] Restoring [$DatabaseName] from '$BackupPath'..."
    $restoreOut = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE DATABASE [$DatabaseName] FROM DISK = N'$sqlBackupPath' WITH REPLACE, RECOVERY, CHECKSUM, STATS = 10;" 2>&1
    $restoreExit = $LASTEXITCODE
    $restoreOut | ForEach-Object { Write-Host $_ }
    if ($restoreExit -ne 0) {
        throw "RESTORE DATABASE failed with exit code $restoreExit."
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
    $diagStateOut = sqlcmd -S $ServerInstance -d master -E -b -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc, is_read_only FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $diagStateExit = $LASTEXITCODE
    $diagStateOut | ForEach-Object { Write-Host $_ }
    if ($diagStateExit -ne 0) { Write-Warning "Diagnostic sys.databases query failed (exit code $diagStateExit)." }

    Write-Host "--- External user sessions referencing [$DatabaseName] ---"
    $diagSessOut = sqlcmd -S $ServerInstance -d master -E -b -W -Q "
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
ORDER BY s.session_id;" 2>&1
    $diagSessExit = $LASTEXITCODE
    $diagSessOut | ForEach-Object { Write-Host $_ }
    if ($diagSessExit -ne 0) { Write-Warning "Diagnostic session query failed (exit code $diagSessExit); do NOT assume zero external sessions." }

    Write-Host "--- Recent restore history (msdb) ---"
    $diagHistOut = sqlcmd -S $ServerInstance -d master -E -b -W -Q "SET NOCOUNT ON; SELECT TOP 5 restore_date, destination_database_name, restore_type, replace, recovery FROM msdb.dbo.restorehistory WHERE destination_database_name = N'$DatabaseName' ORDER BY restore_date DESC;" 2>&1
    $diagHistExit = $LASTEXITCODE
    $diagHistOut | ForEach-Object { Write-Host $_ }
    if ($diagHistExit -ne 0) { Write-Warning "Diagnostic msdb.dbo.restorehistory query failed (exit code $diagHistExit)." }

    Write-Host "==============================================================" -ForegroundColor Red
    throw
}
finally {
    # ALWAYS inspect [$DatabaseName] state from master once recovery has begun (no flag gating).
    Write-Host "[finally] Inspecting [$DatabaseName] state from master..."
    $stateLines = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $stateExit = $LASTEXITCODE
    if ($stateExit -ne 0) {
        $stateLines | ForEach-Object { Write-Host $_ }
        Write-Error "[finally] CRITICAL: Failed to query [$DatabaseName] state from master (exit code $stateExit). Keep maintenance mode ENABLED, do NOT start RMS-BACKEND, and escalate to DBA."
    }
    else {
        $dbState = ($stateLines | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
        Write-Host "[finally] Observed database state: $dbState"

        if ($dbState -like "ONLINE|*") {
            if ($dbState -in @("ONLINE|SINGLE_USER", "ONLINE|RESTRICTED_USER")) {
                Write-Host "[finally] [$DatabaseName] is $dbState; attempting ALTER DATABASE [$DatabaseName] SET MULTI_USER from master..."
                $muOut = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET MULTI_USER;" 2>&1
                $muExit = $LASTEXITCODE
                if ($muExit -ne 0) {
                    Write-Error "[finally] CRITICAL: Failed to return [$DatabaseName] from $dbState to MULTI_USER (exit code $muExit). Keep maintenance mode ENABLED, do NOT start RMS-BACKEND, and escalate to DBA."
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
    }

    Write-Host "[finally] Final database status (queried from master):"
    $finalOut = sqlcmd -S $ServerInstance -d master -E -b -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc, is_read_only FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $finalExit = $LASTEXITCODE
    $finalOut | ForEach-Object { Write-Host $_ }
    if ($finalExit -ne 0) {
        Write-Warning "[finally] Final sys.databases status query failed (exit code $finalExit)."
    }
}
```

3. **Verify the restored `RMS` database:**
   - Confirm `state_desc = ONLINE` and `user_access_desc = MULTI_USER`.
   - Confirm `OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U')` is `NULL`.
   - Re-run the Stage C metadata/count/checksum/sequence/identity query and confirm 100% parity with the pre-adoption snapshot (`$preLog`).
   - Confirm `DisabledOrUntrustedChecks = 0` and `DisabledTriggers = 0`.
4. **Reopen the application:** Start `RMS-BACKEND`, confirm clean startup and smoke-test core read endpoints, exit maintenance mode, and log the rollback outcome and root cause before scheduling any retry.
