# RMS — Live Database EF Core Adoption Runbook & Recovery Plan

This runbook governs the one-time EF Core baseline adoption and Phase 2 schema convergence for the primary `RMS` database on `(localdb)\MSSQLLocalDB`.

- **Target repository & branch:** `C:\Users\basil\Downloads\RMS\RMS` on `codex/rms-schema-convergence`
- **Migration chain:**
  1. `20261125205907_InitialRmsSchema` (adopted without executing `Up()`)
  2. `20261126160943_ConvergeRmsSchema` (applied forward via `--apply-migrations`)
- **Non-negotiable safety invariants:**
  - **Never** execute `dotnet ef database update 0`, `EnsureCreated()`, or `EnsureDeleted()` against `RMS`.
  - **Never** proceed to adoption without a **fresh, post-quiesce, checksum-verified** backup and a **verified second independent copy outside the project directory** backed by operator-attested independent physical storage.
  - **No same-disk override exists in this runbook.** A same-disk backup may be retained for additional convenience, but it cannot satisfy the mandatory independent-copy prerequisite. Any formal exception policy is outside this runbook and is not implemented here.
  - **The earlier Phase 3 disposable-database drill did not adopt, migrate, or modify the original `RMS` database.**

---

## Backup Distinction: Phase 3 Test Artifact vs. Mandatory Live Backup

| Backup Artifact | Purpose | Status for Live Adoption |
| --- | --- | --- |
| **Existing Phase 3 preflight/test backup**<br>`outputs/RMS_pre_live_adoption_20261126_191403.bak`<br>(`COPY_ONLY, CHECKSUM`, `6,511,104` bytes, verified `2026-11-26` via `RESTORE VERIFYONLY` + disposable restore/adoption/convergence drill) | Historical dry-run and preflight drill artifact proving that the adoption and convergence chain succeeds on a restored copy of `RMS`. That disposable drill did **not** adopt or modify the primary `RMS` database. | **TEST ARTIFACT ONLY — DO NOT USE AS THE LIVE RECOVERY BACKUP.** Any database activity after `2026-11-26 19:14:03` is missing from this file. |
| **Fresh live-adoption backup (Primary + Independent Off-Project Copy)**<br>`outputs\RMS_live_adoption_<YYYYMMDD_HHMMSS>.bak`<br>**and**<br>`<ExternalBackupRoot>\RMS_live_adoption_<YYYYMMDD_HHMMSS>.bak` | Authoritative point-in-time recovery set created **after** maintenance mode / write quiesce and zero-session verification, immediately before Stage F. | **MANDATORY FOR LIVE ADOPTION.** Both copies must exist, have equal non-zero lengths, match by SHA-256 hash, pass `RESTORE VERIFYONLY WITH CHECKSUM`, pass Stage D storage-separation checks, and have recorded operator physical-storage independence attestation before Stage F begins. |

---

## Explicit Abort Conditions (Mandatory Stop Gates)

Abort the live adoption immediately and keep maintenance mode active (do **not** proceed to Stage F or Stage H, and do **not** reopen application writes if `RMS` was modified) if **any** of the following conditions occurs:

1. **Any active application SQL session:** One or more user sessions referencing `RMS` (active requests via `sys.dm_exec_requests`, idle/active sessions in `RMS` database context via `sys.sysprocesses`, or sessions holding locks on `RMS` via `sys.dm_tran_locks`) remain connected excluding `@@SPID`, or any `RMS-BACKEND` host / RMS background worker / RMS write job process is still running.
2. **Backup verification failure:** `BACKUP DATABASE` exits non-zero, either backup file is missing or zero bytes, primary and secondary file lengths differ, SHA-256 hash comparison between the primary and off-project copies fails, or `RESTORE VERIFYONLY WITH CHECKSUM` fails on either copy.
3. **Baseline verifier errors:** Stage F (`--apply-migrations --adopt-existing-baseline`) returns `Baseline adoption refused:` with structural diagnostics, any `RmsSchemaVerifier` error, or a non-zero exit code.
4. **Unexpected schema or data state:**
   - Pre-adoption `dbo.__EFMigrationsHistory` already exists (`EFHistory <> NULL`), database state is not `ONLINE` / `MULTI_USER`, or pre-adoption counts deviate from expected baseline (`UserTables = 9`, `TotalChecks = 13`, `TotalTriggers = 5`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `ConvergedEmpIndexes = 0`).
   - Post-adoption state deviates from Stage C on any table row count, table checksum, sequence `current_value`, or `Statuses` identity value, or shows unexpected DDL changes beyond `dbo.__EFMigrationsHistory`, `IX_Employees_DepartmentID`, and `IX_Employees_ManagerId`, or any disabled/untrusted check constraint or disabled trigger.
5. **Missing, shared-disk, or unverified independent backup:** Either the fresh post-quiesce primary backup or the second independent off-project backup copy is missing, has not passed `RESTORE VERIFYONLY WITH CHECKSUM` in the current change window, shares a Windows-visible disk with the repository or any RMS data/log file, involves an unsupported mount point/junction/reparse point or unmappable volume, lacks explicit operator physical-storage independence attestation in the change record, or attempts to rely only on the earlier Phase 3 test backup (`RMS_pre_live_adoption_20261126_191403.bak`).

---

## 1. Live Adoption Runbook (Stages A–L)

### Session Continuity Requirement

- Execute **all Stages A–L sequentially in the SAME elevated Administrator PowerShell session** from the repository root (`C:\Users\basil\Downloads\RMS\RMS`) on the approved branch (`codex/rms-schema-convergence`).
- Stages share in-session variables (`$sessionQuery`, `$runTs`, `$preLog`, `$preStatePath`, `$preState`, `$primaryBak`, `$secondaryBak`, `$postLog`, `$storageAttestation`, `$env:ASPNETCORE_ENVIRONMENT`).
- If a shell restarts mid-window, **do not continue blindly**: re-verify Stages A–B and explicitly reconstruct any required variables (or reload `$preStatePath`) before resuming. Each dependent stage checks its prerequisite variables and fails closed if they are missing.

### Stage A — Enable Maintenance Mode & Stop All Application Write Processes

1. Enable maintenance mode (block incoming user/API writes at the reverse proxy, frontend gateway, or host configuration) and announce the maintenance window.
2. Stop all running `RMS-BACKEND` API host instances, known RMS background workers/schedulers, and any RMS frontend development proxy (`vite` / dev server) sending writes to `RMS`.
3. Inspect running processes using **exact executable and command-line patterns** (`Win32_Process`), distinguishing:
   - **Blockers:** `RMS-BACKEND Host`, `Known RMS Worker / Scheduler`, and `Known RMS Frontend Dev Proxy`.
   - **Non-blocking (informational only):** Unrelated PowerShell, Node.js, `.NET`, build/test/EF CLI (`dotnet build`, `dotnet test`, `dotnet restore`, `dotnet ef`, MSBuild, VBCSCompiler, testhost), and IDE/editor helper processes—even if their working directory or arguments reference the repository path.
   - **Fail-closed safety rule:** If `Win32_Process` enumeration fails, access is denied, or `ExecutablePath`/`CommandLine` metadata cannot be inspected for any candidate process, Stage A **aborts immediately**. Never treat an incomplete process scan as zero RMS blockers.

```powershell
$repoRoot  = "C:\Users\basil\Downloads\RMS\RMS"
$frontRoot = Join-Path $repoRoot "FrontEnd"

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
    # Note: Win32_Process does not expose working directory, so a dev server or dotnet run launched with a relative
    # command line may not match automatically; see the mandatory manual port/listener check below.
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

# Manual listener check for RMS backend (launchSettings.json: 5190 HTTP, 7167 HTTPS) and Vite (5173 dev, 4173 preview)
Write-Host "=== Listening RMS Backend & Frontend Ports (5173, 4173, 5190, 7167) ==="
$rmsListeners = @(Get-NetTCPConnection -State Listen -LocalPort 5173, 4173, 5190, 7167 -ErrorAction SilentlyContinue |
    Select-Object LocalAddress, LocalPort, OwningProcess, @{ N = 'ProcessName'; E = { (Get-Process -Id $_.OwningProcess -ErrorAction SilentlyContinue).ProcessName } })
$rmsListeners | Format-Table -AutoSize
if ($rmsListeners.Count -gt 0) {
    throw "ABORT: Active listener(s) detected on RMS frontend/backend ports (5173, 4173, 5190, 7167). Stop the owning process(es) and re-run Stage A."
}
Write-Host "Stage A PASS: 0 detected RMS writer blockers, 0 uninspectable processes, and 0 listeners on ports 5173, 4173, 5190, 7167." -ForegroundColor Green
```

- **Known limitation (not exhaustive):** Because `Win32_Process` does not expose working directories, automatic command-line matching is **not exhaustive** for a frontend Vite dev server (`FrontEnd/package.json`: `"dev": "vite"`, `"preview": "vite preview"`) or a `dotnet run` command launched with relative arguments from inside `RMS-BACKEND`. The listener check on ports `5173` (Vite dev), `4173` (Vite preview), `5190` (`launchSettings.json` HTTP), and `7167` (`launchSettings.json` HTTPS) plus manual review of any remaining `node.exe` / `dotnet.exe` processes is mandatory before leaving Stage A.
- **Expected output:** `RMS blocker count: 0`, `Uninspectable count: 0`, zero listeners on `5173`, `4173`, `5190`, `7167`, and operator review confirms zero RMS frontend dev proxies or custom-port hosts.
- **Abort condition:** Any `RMS-BACKEND Host`, `Known RMS Worker / Scheduler`, or `Known RMS Frontend Dev Proxy` process remains running, any listener exists on `5173`/`4173`/`5190`/`7167`, **or** process enumeration/metadata inspection fails (`Uninspectable count > 0`). **Abort before Stage B.**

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

Before trusting a zero-row result during a live change window, validate in the same session that the detector actively catches idle `RMS` sessions:

1. Open an idle read-only SQL connection to `RMS` (with `Pooling=false` so closing immediately ends the session, and execute `SELECT DB_NAME();` so both current database context and shared database locks are established).
2. Run the Stage B `$sessionQuery` from a separate connection to `master` and verify `$LASTEXITCODE -eq 0`.
3. Confirm the idle `RMS` session is returned (`status = sleeping`, `DetectionSources` containing `CurrentDbContext, HeldLock`).
4. Close and dispose the idle connection.
5. Re-run `$sessionQuery` from `master`, verify `$LASTEXITCODE -eq 0`, and confirm **zero** external `RMS` sessions remain.

```powershell
if ([string]::IsNullOrWhiteSpace($sessionQuery)) {
    throw "ABORT: `$sessionQuery is not defined in this PowerShell session. Run the Stage B session-detection block in this same session first."
}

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

### Stage C — Capture & Programmatically Validate Pre-Adoption Database State

With all writes quiesced and zero active sessions confirmed, capture structured pipe-delimited records from `RMS`, parse every record into `$preState`, **programmatically assert every required pre-adoption value**, and **only then** persist `$preLog` and `$preStatePath`:

```powershell
$expectedRepoRoot = [System.IO.Path]::GetFullPath("C:\Users\basil\Downloads\RMS\RMS").TrimEnd('\')
$currentDir       = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
if (-not $currentDir.Equals($expectedRepoRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not (Test-Path -LiteralPath (Join-Path $currentDir '.git'))) {
    throw "ABORT (FAIL CLOSED): Stage C must run from the RMS Git repository root '$expectedRepoRoot' (current directory: '$currentDir')."
}
$outputsDir = Join-Path $currentDir 'outputs'
if (-not (Test-Path -LiteralPath $outputsDir -PathType Container)) {
    throw "ABORT (FAIL CLOSED): Expected outputs directory '$outputsDir' does not exist. Create or verify the repository outputs directory before proceeding."
}

$runTs        = Get-Date -Format 'yyyyMMdd_HHmmss'
$preLog       = Join-Path $outputsDir "RMS_pre_adoption_state_$runTs.txt"
$preStatePath = Join-Path $outputsDir "RMS_pre_adoption_state_$runTs.json"

$preQuery = @"
SET NOCOUNT ON;
SELECT N'META|CapturedUtc|' + CONVERT(nvarchar(30), SYSUTCDATETIME(), 126)
UNION ALL SELECT N'META|DatabaseState|' + state_desc FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|UserAccess|' + user_access_desc FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|EFHistory|' + ISNULL(CAST(OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') AS nvarchar(30)), N'NULL')
UNION ALL SELECT N'METRIC|UserTables|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT N'METRIC|DisabledOrUntrustedChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT N'METRIC|DisabledTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT N'METRIC|TotalChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints
UNION ALL SELECT N'METRIC|TotalTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT N'METRIC|ConvergedEmpIndexes|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId')
UNION ALL SELECT N'TABLE|AuthSessions|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.AuthSessions
UNION ALL SELECT N'TABLE|EmployeeLevels|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.EmployeeLevels
UNION ALL SELECT N'TABLE|Employees|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.Employees
UNION ALL SELECT N'TABLE|LoginAttempts|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.LoginAttempts
UNION ALL SELECT N'TABLE|MedicalDocuments|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.MedicalDocuments
UNION ALL SELECT N'TABLE|RequestDecisionAudit|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.RequestDecisionAudit
UNION ALL SELECT N'TABLE|Statuses|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.Statuses
UNION ALL SELECT N'TABLE|Transactions|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.Transactions
UNION ALL SELECT N'TABLE|TransactionTypes|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.TransactionTypes
UNION ALL SELECT N'SEQ|' + name + N'|' + CAST(CAST(current_value AS bigint) AS nvarchar(30)) FROM sys.sequences WHERE is_ms_shipped = 0
UNION ALL SELECT N'IDENT|Statuses|' + ISNULL(CAST(CAST(IDENT_CURRENT(N'dbo.Statuses') AS bigint) AS nvarchar(30)), N'NULL');
"@

$preOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q $preQuery 2>&1
$sqlExit = $LASTEXITCODE
if ($sqlExit -ne 0) {
    $preOut | ForEach-Object { Write-Host $_ }
    throw "ABORT: Stage C pre-adoption snapshot sqlcmd failed (exit code $sqlExit). Baseline log was NOT written."
}

$preLines = @($preOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($preLines.Count -eq 0) {
    throw "ABORT: Stage C pre-adoption snapshot returned empty output. Baseline log was NOT written."
}

$preState = @{
    Meta      = @{}
    Metrics   = @{}
    Tables    = @{}
    Sequences = @{}
    Ident     = @{}
}

foreach ($line in $preLines) {
    $p = $line -split '\|'
    switch ($p[0]) {
        'META' {
            if ($p.Count -ne 3 -or [string]::IsNullOrWhiteSpace($p[1]) -or [string]::IsNullOrWhiteSpace($p[2])) {
                throw "ABORT: Stage C malformed META record '$line'. Baseline log was NOT written."
            }
            if ($preState.Meta.ContainsKey($p[1])) { throw "ABORT: Stage C duplicate META key '$($p[1])'." }
            $preState.Meta[$p[1]] = $p[2]
        }
        'METRIC' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT: Stage C malformed METRIC record '$line'. Baseline log was NOT written."
            }
            if ($preState.Metrics.ContainsKey($p[1])) { throw "ABORT: Stage C duplicate METRIC key '$($p[1])'." }
            $preState.Metrics[$p[1]] = [int]$p[2]
        }
        'TABLE' {
            if ($p.Count -ne 4 -or $p[2] -notmatch '^\d+$' -or ($p[3] -ne 'NULL' -and $p[3] -notmatch '^-?\d+$')) {
                throw "ABORT: Stage C malformed TABLE record '$line'. Baseline log was NOT written."
            }
            if ($preState.Tables.ContainsKey($p[1])) { throw "ABORT: Stage C duplicate TABLE key '$($p[1])'." }
            $preState.Tables[$p[1]] = @{ Count = [int]$p[2]; Checksum = $p[3] }
        }
        'SEQ' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT: Stage C malformed SEQ record '$line'. Baseline log was NOT written."
            }
            if ($preState.Sequences.ContainsKey($p[1])) { throw "ABORT: Stage C duplicate SEQ key '$($p[1])'." }
            $preState.Sequences[$p[1]] = [long]$p[2]
        }
        'IDENT' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT: Stage C malformed IDENT record '$line'. Baseline log was NOT written."
            }
            if ($preState.Ident.ContainsKey($p[1])) { throw "ABORT: Stage C duplicate IDENT key '$($p[1])'." }
            $preState.Ident[$p[1]] = [long]$p[2]
        }
        default {
            throw "ABORT: Stage C unexpected SQL output line '$line'. Baseline log was NOT written."
        }
    }
}

$preFailures = @()
if ([string]::IsNullOrWhiteSpace($preState.Meta['CapturedUtc'])) { $preFailures += "Missing META.CapturedUtc" }
if ($preState.Meta['DatabaseState'] -ne 'ONLINE')     { $preFailures += "Expected DatabaseState=ONLINE, got '$($preState.Meta['DatabaseState'])'" }
if ($preState.Meta['UserAccess'] -ne 'MULTI_USER')    { $preFailures += "Expected UserAccess=MULTI_USER, got '$($preState.Meta['UserAccess'])'" }
if ($preState.Meta['EFHistory'] -ne 'NULL')           { $preFailures += "Expected EFHistory=NULL, got '$($preState.Meta['EFHistory'])'" }

$expectedPreMetrics = [ordered]@{
    UserTables                = 9
    DisabledOrUntrustedChecks = 0
    DisabledTriggers          = 0
    TotalChecks               = 13
    TotalTriggers             = 5
    ConvergedEmpIndexes       = 0
}
foreach ($k in $expectedPreMetrics.Keys) {
    if (-not $preState.Metrics.ContainsKey($k)) {
        $preFailures += "Missing METRIC.$k"
    }
    elseif ($preState.Metrics[$k] -ne $expectedPreMetrics[$k]) {
        $preFailures += "METRIC.$k expected $($expectedPreMetrics[$k]), got $($preState.Metrics[$k])"
    }
}

$expectedTables = @(
    'AuthSessions', 'EmployeeLevels', 'Employees', 'LoginAttempts', 'MedicalDocuments',
    'RequestDecisionAudit', 'Statuses', 'Transactions', 'TransactionTypes'
)
foreach ($tbl in $expectedTables) {
    if (-not $preState.Tables.ContainsKey($tbl)) {
        $preFailures += "Missing TABLE.$tbl row-count/checksum record"
    }
}
if ($preState.Tables.Count -ne $expectedTables.Count) {
    $preFailures += "Expected $($expectedTables.Count) table records, got $($preState.Tables.Count)"
}

$expectedSequences = @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')
foreach ($seq in $expectedSequences) {
    if (-not $preState.Sequences.ContainsKey($seq)) {
        $preFailures += "Missing SEQ.$seq"
    }
}
if ($preState.Sequences.Count -ne $expectedSequences.Count) {
    $preFailures += "Expected $($expectedSequences.Count) sequence records, got $($preState.Sequences.Count)"
}

if (-not $preState.Ident.ContainsKey('Statuses')) {
    $preFailures += "Missing IDENT.Statuses"
}

if ($preFailures.Count -gt 0) {
    Write-Host "Stage C assertion failures:" -ForegroundColor Red
    $preFailures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    throw "ABORT: Stage C pre-adoption state validation failed ($($preFailures.Count) failure(s)). Baseline log was NOT written."
}

$preText = $preLines -join [Environment]::NewLine
Set-Content -LiteralPath $preLog -Value $preText -Encoding UTF8
$preState | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $preStatePath -Encoding UTF8
Write-Host $preText
Write-Host "Stage C PASS: All pre-adoption assertions succeeded. Baseline saved to $preLog and $preStatePath." -ForegroundColor Green
```

- **Expected output:** `sqlcmd` exits `0`, every structured assertion passes (`ONLINE`, `MULTI_USER`, `EFHistory = NULL`, `UserTables = 9`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 0`, all 9 tables, both sequences `RMS_EmployeeIdSequence` and `RMS_TransactionIdSequence`, and `Statuses` identity), and both `$preLog` and `$preStatePath` are written.
- **Abort condition:** Non-zero `sqlcmd` exit code, empty/malformed record, wrong working directory or missing `outputs/`, or any failed assertion. **Baseline files are not written; abort and investigate before Stage D.**

### Stage D — Create a Fresh `COPY_ONLY, CHECKSUM` Backup & Independent Off-Project Copy

Take a **brand-new** backup of the quiesced `RMS` database immediately prior to adoption, then copy it to a **real, operator-configured independent backup destination outside the repository**:

- **Preferred independent storage targets:**
  1. A **physically separate external drive** (e.g., dedicated USB/external SSD such as `E:\RMS_Backups`), or
  2. **Independent network backup storage** (e.g., a dedicated UNC share on a separate host such as `\\backup-host\RMS_Backups`).
- **Automated vs. Operator Storage-Independence Boundary (CRITICAL DISTINCTION):**
  - **A. What Stage D verifies automatically (Windows-visible storage separation only):**
    - Verifies the working directory is the exact RMS Git repository root (`C:\Users\basil\Downloads\RMS\RMS`) and `outputs\` exists.
    - Verifies the backup destination is strictly outside the repository root using a separator-aware, case-insensitive check (rejecting `$repoRoot` and any descendant, while permitting unrelated sibling directories such as `C:\Users\basil\Downloads\RMS\RMS_Backups`).
    - Queries `sys.master_files` from `master` for `DB_ID(N'RMS')` to capture every data (`ROWS`) and transaction-log (`LOG`) file `physical_name` and verifies each file path is accessible.
    - Walks every path segment of the repository, every local RMS data/log file, and any local backup destination to **detect and abort on any NTFS mount point, directory junction, symbolic link, or other `ReparsePoint`** (because `[System.IO.Path]::GetPathRoot()` alone does not resolve mounted volumes or junctions to their true backing disk).
    - Resolves Windows-visible `DiskNumber`(s) via `Get-Partition` for the repository drive, every local RMS database-file drive, and any local backup drive, and **unconditionally aborts** if any Windows-visible `DiskNumber` is shared, unmappable, or cannot be queried.
    - For UNC destinations, rejects loopback/local-host names and local IP addresses (`localhost`, `127.0.0.0/8`, `::1`, local computer name, local FQDN, local interface IPs, and DNS resolutions matching loopback/local NIC IPs) and rejects any UNC host known to host an RMS database file in `sys.master_files`.
  - **B. What ONLY the operator can verify (remains `NOT PROVEN` until operator attestation is recorded):**
    - `Get-Partition` `DiskNumber` proves **Windows-visible disk separation only**—it does **NOT** conclusively prove separate underlying physical hardware or independent failure domains.
    - Neither a distinct Windows `DiskNumber` nor a different UNC hostname proves that the backup destination is **not**:
      - A **VHD / VHDX** virtual disk file stored on the database disk,
      - Another virtual disk on the **same VM datastore / hypervisor host**,
      - A second volume carved from the **same Windows Storage Spaces pool**,
      - A second LUN/volume on the **same RAID group, SAN controller, or physical disk enclosure**, or
      - A remote UNC share whose backend storage shares the same failure domain as the database's active data/log files.
    - **Mandatory operator attestation:** Before Stage D is considered complete, the operator must physically verify the backup storage topology and record an explicit storage-independence attestation (`$OperatorPhysicalStorageAttestation` / `$ConfirmUncIsIndependentStorage`) in the change record. Underlying physical hardware independence remains **`NOT PROVEN`** until that operator verification is actually performed and archived.
- **No same-disk override:** A shared Windows-visible disk causes an **unconditional abort**. A same-disk backup may be kept as an extra convenience copy, but it cannot satisfy the mandatory independent-copy prerequisite.

```powershell
$expectedRepoRoot = [System.IO.Path]::GetFullPath("C:\Users\basil\Downloads\RMS\RMS").TrimEnd('\')
$repoRoot         = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
if (-not $repoRoot.Equals($expectedRepoRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not (Test-Path -LiteralPath (Join-Path $repoRoot '.git'))) {
    throw "ABORT (FAIL CLOSED): Stage D must run from the RMS Git repository root '$expectedRepoRoot' (current directory: '$repoRoot')."
}
$outputsDir = Join-Path $repoRoot 'outputs'
if (-not (Test-Path -LiteralPath $outputsDir -PathType Container)) {
    throw "ABORT (FAIL CLOSED): Expected outputs directory '$outputsDir' does not exist."
}

$bakTs      = Get-Date -Format 'yyyyMMdd_HHmmss'
$primaryBak = Join-Path $outputsDir "RMS_live_adoption_$bakTs.bak"

# REQUIRED: Replace with a REAL independent backup destination OUTSIDE the repository root.
# Examples: external physical drive "E:\RMS_Backups" or dedicated network share "\\backup-host\RMS_Backups".
$externalDir = "<REQUIRED_EXTERNAL_OR_NETWORK_BACKUP_DIR>"

# REQUIRED FOR ALL DESTINATIONS: Set to $true ONLY after the operator has physically verified that the destination
# is NOT a VHD/VHDX on the database disk and does NOT share a Storage Spaces pool, RAID group, SAN/LUN failure domain,
# VM datastore, or physical storage device with the RMS database files or repository.
$OperatorAttestsPhysicalIndependence = $false
$OperatorAttestationNote             = "<REQUIRED: e.g., Verified dedicated external USB SSD (Serial X) / separate NAS host Y not hosting RMS data files>"

# REQUIRED FOR UNC DESTINATIONS ONLY: Set to $true ONLY after verifying the remote UNC host does NOT store the
# RMS database's active (or only active) data/log files and does not share the same underlying storage failure domain.
$ConfirmUncIsIndependentStorage = $false

if ([string]::IsNullOrWhiteSpace($externalDir) -or $externalDir -match '^<.*>$') {
    throw "ABORT: Configure `$externalDir with a real external drive (e.g. E:\RMS_Backups) or dedicated network share (e.g. \\backup-host\RMS_Backups) before proceeding."
}
if (-not (Test-Path -LiteralPath $externalDir -PathType Container)) {
    throw "ABORT: Configured backup destination does not exist or is not reachable: '$externalDir'. Mount the external drive or connect network storage before proceeding."
}
if (-not $OperatorAttestsPhysicalIndependence -or
    [string]::IsNullOrWhiteSpace($OperatorAttestationNote) -or
    $OperatorAttestationNote -match '^<.*>$') {
    throw "ABORT (FAIL CLOSED): Underlying physical storage independence is NOT PROVEN by automated checks alone. Physically verify backup storage topology (no VHD/VHDX on DB disk, no shared Storage Spaces/RAID/SAN/VM datastore), record `$OperatorAttestationNote, set `$OperatorAttestsPhysicalIndependence = `$true, and re-run Stage D."
}

$resolvedExternal = [System.IO.Path]::GetFullPath((Resolve-Path -LiteralPath $externalDir).Path).TrimEnd('\')

# Separator-aware, case-insensitive repository containment check (rejects root and descendants; allows sibling dirs like RMS_Backups)
$repoPrefix = "$repoRoot\"
if ($resolvedExternal.Equals($repoRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    $resolvedExternal.StartsWith($repoPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): External backup path '$resolvedExternal' must be strictly OUTSIDE the repository root '$repoRoot'."
}

# Helper: reject NTFS volume mount points, directory junctions, symbolic links, or other reparse points along a local path
function Assert-NoReparsePointInLocalPath {
    param(
        [Parameter(Mandatory = $true)][string]$LocalPath,
        [Parameter(Mandatory = $true)][string]$Label
    )
    $full = [System.IO.Path]::GetFullPath($LocalPath).TrimEnd('\')
    $root = [System.IO.Path]::GetPathRoot($full)
    if ($root -notmatch '^[A-Za-z]:\\?$') {
        throw "ABORT (FAIL CLOSED): $Label ('$LocalPath') does not have a standard local drive root ('$root'). Backing volume cannot be established."
    }
    $rootNorm = $root.TrimEnd('\')
    $cursor   = $full
    while ($cursor -and -not $cursor.Equals($rootNorm, [System.StringComparison]::OrdinalIgnoreCase)) {
        try {
            $item = Get-Item -LiteralPath $cursor -Force -ErrorAction Stop
        }
        catch {
            throw "ABORT (FAIL CLOSED): Cannot inspect path segment '$cursor' for $Label ($($_.Exception.Message)). Backing volume cannot be established."
        }
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "ABORT (FAIL CLOSED): $Label ('$LocalPath') traverses a reparse point / NTFS mount point / junction at '$cursor'. [System.IO.Path]::GetPathRoot() cannot establish the true backing volume across reparse points."
        }
        $parent = Split-Path -Path $cursor -Parent
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $cursor) { break }
        $cursor = $parent.TrimEnd('\')
    }
}

# Helper: resolve Windows-visible DiskNumber(s) for a local drive letter via Get-Partition (fail closed on any error)
function Get-WindowsVisibleDiskNumbers {
    param(
        [Parameter(Mandatory = $true)][string]$DriveLetter,
        [Parameter(Mandatory = $true)][string]$Label
    )
    try {
        $parts = @(Get-Partition -DriveLetter $DriveLetter -ErrorAction Stop)
    }
    catch {
        throw "ABORT (FAIL CLOSED): Failed to query Windows-visible DiskNumber for $Label (Drive ${DriveLetter}:) via Get-Partition ($($_.Exception.Message))."
    }
    $diskNums = @($parts | Where-Object { $null -ne $_.DiskNumber } | Select-Object -ExpandProperty DiskNumber -Unique)
    if ($diskNums.Count -eq 0) {
        throw "ABORT (FAIL CLOSED): $Label (Drive ${DriveLetter}:) could not be mapped to a Windows-visible DiskNumber."
    }
    return $diskNums
}

# 1. Query sys.master_files from master to discover EVERY RMS data (ROWS) and transaction-log (LOG) file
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

$dbFilesOut  = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -h -1 -W -Q $dbFilesQuery 2>&1
$dbFilesExit = $LASTEXITCODE
if ($dbFilesExit -ne 0) {
    $dbFilesOut | ForEach-Object { Write-Host $_ }
    throw "ABORT (FAIL CLOSED): Stage D sys.master_files query for DB_ID(N'RMS') failed (exit code $dbFilesExit). Cannot determine storage hosting RMS database files."
}

$dbFileRecords = @()
foreach ($rawLine in @($dbFilesOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })) {
    $parts = $rawLine -split '\|', 2
    if ($parts.Count -ne 2 -or [string]::IsNullOrWhiteSpace($parts[0]) -or [string]::IsNullOrWhiteSpace($parts[1])) {
        throw "ABORT (FAIL CLOSED): Unexpected sys.master_files output '$rawLine'. Cannot establish storage for RMS database files."
    }
    $fileType = $parts[0].Trim()
    $physPath = $parts[1].Trim()
    $normPath = $physPath -replace '^\\\\\?\\(?=[A-Za-z]:\\)', ''

    if (-not (Test-Path -LiteralPath $normPath -PathType Leaf)) {
        throw "ABORT (FAIL CLOSED): RMS database file path reported by sys.master_files is unavailable or inaccessible: '$physPath' ($fileType). Storage separation cannot be established."
    }

    if ($normPath.StartsWith('\\')) {
        $fileUncHost = ($normPath.TrimStart('\') -split '\\')[0]
        if ([string]::IsNullOrWhiteSpace($fileUncHost)) {
            throw "ABORT (FAIL CLOSED): Could not determine UNC host for RMS database file '$physPath' ($fileType)."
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
        Assert-NoReparsePointInLocalPath -LocalPath $normPath -Label "RMS $fileType file '$physPath'"
        $fileRoot  = [System.IO.Path]::GetPathRoot($normPath)
        $fileDrive = $fileRoot.Substring(0, 1).ToUpperInvariant()
        $fileDisks = @(Get-WindowsVisibleDiskNumbers -DriveLetter $fileDrive -Label "RMS $fileType file '$physPath'")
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
    throw "ABORT (FAIL CLOSED): sys.master_files returned zero files for database RMS."
}
if (-not ($dbFileRecords | Where-Object { $_.FileType -ieq 'ROWS' }) -or
    -not ($dbFileRecords | Where-Object { $_.FileType -ieq 'LOG' })) {
    throw "ABORT (FAIL CLOSED): sys.master_files for RMS did not return both data (ROWS) and transaction-log (LOG) files."
}

Write-Host "Captured RMS database files and Windows-visible disk mapping (from sys.master_files):"
$dbFileRecords | Select-Object FileType, StorageKind, DriveLetter, @{ N = 'WindowsDiskNumbers'; E = { $_.DiskNumbers -join ',' } }, PhysicalName | Format-Table -AutoSize

# 2. Validate repository path (no reparse points) and resolve Windows-visible DiskNumber(s)
Assert-NoReparsePointInLocalPath -LocalPath $repoRoot -Label "repository root"
$repoDriveLetter = ([System.IO.Path]::GetPathRoot($repoRoot)).Substring(0, 1).ToUpperInvariant()
$repoDiskNums    = @(Get-WindowsVisibleDiskNumbers -DriveLetter $repoDriveLetter -Label "repository volume")

# 3. Fail-closed storage separation check against repository AND every RMS data/log file
$storageAttestation = $null
if ($resolvedExternal.StartsWith('\\')) {
    $uncHostRaw  = ($resolvedExternal.TrimStart('\') -split '\\')[0]
    $uncHostNorm = $uncHostRaw.Trim('[', ']')
    if ([string]::IsNullOrWhiteSpace($uncHostNorm)) {
        throw "ABORT (FAIL CLOSED): Could not parse host name from UNC destination '$resolvedExternal'."
    }

    # Collect local host names, FQDN, loopback names, and local interface IPs
    $localNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($n in @('localhost', 'localhost.localdomain', '127.0.0.1', '::1', '0.0.0.0', '::', $env:COMPUTERNAME)) {
        if (-not [string]::IsNullOrWhiteSpace($n)) { $null = $localNames.Add($n) }
    }
    try {
        $dnsHostName = [System.Net.Dns]::GetHostName()
        if ($dnsHostName) { $null = $localNames.Add($dnsHostName) }
        $fqdn = ([System.Net.Dns]::GetHostEntry($dnsHostName)).HostName
        if ($fqdn) { $null = $localNames.Add($fqdn) }
    }
    catch {
        Write-Warning "Could not query local DNS FQDN ($($_.Exception.Message)); continuing with local interface IP checks."
    }

    $localIps = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($ni in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        foreach ($ua in $ni.GetIPProperties().UnicastAddresses) {
            if ($null -ne $ua.Address) { $null = $localIps.Add($ua.Address.ToString()) }
        }
    }

    # Check literal hostname/IP against local names, loopback patterns, and local NIC IPs
    $parsedIp = $null
    if ($localNames.Contains($uncHostNorm) -or $localIps.Contains($uncHostNorm) -or $uncHostNorm -match '^127\.') {
        throw "ABORT (FAIL CLOSED): UNC destination '$resolvedExternal' targets local host/loopback '$uncHostNorm' and does not provide independent backup storage."
    }
    if ([System.Net.IPAddress]::TryParse($uncHostNorm, [ref]$parsedIp)) {
        if ([System.Net.IPAddress]::IsLoopback($parsedIp) -or $localIps.Contains($parsedIp.ToString())) {
            throw "ABORT (FAIL CLOSED): UNC destination IP '$uncHostNorm' resolves to a loopback or local interface address."
        }
    }
    else {
        # Resolve UNC hostname via DNS to catch aliases/CNAMEs pointing to loopback or local NIC IPs
        try {
            $resolvedAddrs = @([System.Net.Dns]::GetHostAddresses($uncHostNorm))
        }
        catch {
            throw "ABORT (FAIL CLOSED): Could not resolve UNC host '$uncHostNorm' via DNS ($($_.Exception.Message)). Cannot verify host is not a local alias."
        }
        if ($resolvedAddrs.Count -eq 0) {
            throw "ABORT (FAIL CLOSED): DNS returned zero addresses for UNC host '$uncHostNorm'."
        }
        foreach ($addr in $resolvedAddrs) {
            if ([System.Net.IPAddress]::IsLoopback($addr) -or $localIps.Contains($addr.ToString())) {
                throw "ABORT (FAIL CLOSED): UNC host '$uncHostNorm' resolves to loopback/local address '$($addr.ToString())' and does not provide independent storage."
            }
        }
    }

    $matchingDbUncFiles = @($dbFileRecords | Where-Object { $_.StorageKind -eq 'UNC' -and $_.UncHost.Trim('[', ']') -ieq $uncHostNorm })
    if ($matchingDbUncFiles.Count -gt 0) {
        throw "ABORT (FAIL CLOSED): UNC backup host '$uncHostNorm' also hosts active RMS database file(s): $(($matchingDbUncFiles.PhysicalName) -join '; '). The remote backup host must NOT store active RMS data/log files."
    }

    if (-not $ConfirmUncIsIndependentStorage) {
        throw "ABORT (FAIL CLOSED): UNC path '$resolvedExternal' is NOT automated proof of physical independence. Verify that remote host '$uncHostNorm' resides on independent storage and does NOT store the RMS database's active (or only active) data/log files, then set `$ConfirmUncIsIndependentStorage = `$true and re-run Stage D."
    }

    $storageAttestation = "UNC_OPERATOR_ATTESTATION | Dest=$resolvedExternal | Host=$uncHostNorm | Note=$OperatorAttestationNote"
    Write-Warning "UNC OPERATOR ATTESTATION RECORDED - AUTOMATED PHYSICAL INDEPENDENCE NOT PROVEN. Host '$uncHostNorm' passed local-host/known-DB-host exclusion checks only; underlying remote storage independence relies on operator attestation ($OperatorAttestationNote)."
}
else {
    $uncDbFiles = @($dbFileRecords | Where-Object { $_.StorageKind -eq 'UNC' })
    if ($uncDbFiles.Count -gt 0) {
        throw "ABORT (FAIL CLOSED): One or more RMS database files reside on UNC storage ($(($uncDbFiles.PhysicalName) -join '; ')) while the backup destination '$resolvedExternal' is a local path. Storage separation cannot be established automatically."
    }

    Assert-NoReparsePointInLocalPath -LocalPath $resolvedExternal -Label "backup destination"
    $extDriveLetter = ([System.IO.Path]::GetPathRoot($resolvedExternal)).Substring(0, 1).ToUpperInvariant()
    $extDiskNums    = @(Get-WindowsVisibleDiskNumbers -DriveLetter $extDriveLetter -Label "backup destination")

    $sharedRepoDisks = @($repoDiskNums | Where-Object { $_ -in $extDiskNums })
    $dbFileConflicts = @()
    foreach ($rec in $dbFileRecords) {
        $overlap = @($rec.DiskNumbers | Where-Object { $_ -in $extDiskNums })
        if ($overlap.Count -gt 0) {
            $dbFileConflicts += "$($rec.FileType) '$($rec.PhysicalName)' (Drive $($rec.DriveLetter):, WindowsDisk=$($overlap -join ','))"
        }
    }

    if ($sharedRepoDisks.Count -gt 0 -or $dbFileConflicts.Count -gt 0) {
        $conflictReasons = @()
        if ($sharedRepoDisks.Count -gt 0) {
            $conflictReasons += "repository volume (Drive ${repoDriveLetter}:, shared WindowsDisk=$($sharedRepoDisks -join ','))"
        }
        if ($dbFileConflicts.Count -gt 0) {
            $conflictReasons += "RMS database file(s): $($dbFileConflicts -join '; ')"
        }
        throw "ABORT (FAIL CLOSED): Backup destination '$resolvedExternal' (Drive ${extDriveLetter}:, WindowsDisk=$($extDiskNums -join ',')) shares Windows-visible disk(s) with $($conflictReasons -join ' AND '). Same-disk backups cannot satisfy the mandatory independent-copy prerequisite; no same-disk override is permitted in this runbook."
    }

    $dbSummary = ($dbFileRecords | ForEach-Object { "$($_.FileType):$($_.DriveLetter):[WindowsDisk=$($_.DiskNumbers -join ',')]" }) -join ', '
    $storageAttestation = "LOCAL_WINDOWS_DISK_SEPARATION + OPERATOR_ATTESTATION | Repo=${repoDriveLetter}:[$($repoDiskNums -join ',')] | DB=[$dbSummary] | Backup=${extDriveLetter}:[$($extDiskNums -join ',')] | Note=$OperatorAttestationNote"
    Write-Host "Windows-visible disk separation check passed; underlying physical storage independence requires operator verification. (Repo Drive ${repoDriveLetter}: WindowsDisk=$($repoDiskNums -join ','); RMS DB Files [$dbSummary]; Backup Drive ${extDriveLetter}: WindowsDisk=$($extDiskNums -join ','); Operator attestation: $OperatorAttestationNote)" -ForegroundColor Green
}

$secondaryBak = Join-Path $resolvedExternal "RMS_live_adoption_$bakTs.bak"
if ((Test-Path -LiteralPath $primaryBak) -or (Test-Path -LiteralPath $secondaryBak)) {
    throw "ABORT: Backup target already exists. Generate a new timestamp."
}

$sqlPrimaryBak = $primaryBak.Replace("'", "''")
$bakOut  = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "BACKUP DATABASE [RMS] TO DISK = N'$sqlPrimaryBak' WITH COPY_ONLY, CHECKSUM, STATS = 10, DESCRIPTION = N'RMS fresh post-quiesce pre-live adoption backup ($bakTs)';" 2>&1
$sqlExit = $LASTEXITCODE
$bakOut | ForEach-Object { Write-Host $_ }
if ($sqlExit -ne 0) {
    throw "ABORT: BACKUP DATABASE failed with exit code $sqlExit."
}

if (-not (Test-Path -LiteralPath $primaryBak -PathType Leaf)) {
    throw "ABORT: Primary backup file was not created at '$primaryBak'."
}
$primaryLen = (Get-Item -LiteralPath $primaryBak -ErrorAction Stop).Length
if ($primaryLen -le 0) {
    throw "ABORT: Primary backup file '$primaryBak' is 0 bytes."
}

Copy-Item -LiteralPath $primaryBak -Destination $secondaryBak -ErrorAction Stop

if (-not (Test-Path -LiteralPath $secondaryBak -PathType Leaf)) {
    throw "ABORT: Secondary off-project backup file was not created at '$secondaryBak'."
}
$secondaryLen = (Get-Item -LiteralPath $secondaryBak -ErrorAction Stop).Length
if ($secondaryLen -le 0 -or $secondaryLen -ne $primaryLen) {
    throw "ABORT: Backup file length mismatch or zero-byte secondary copy (primary=$primaryLen bytes, secondary=$secondaryLen bytes)."
}

$hPrimary   = (Get-FileHash -LiteralPath $primaryBak -Algorithm SHA256).Hash
$hSecondary = (Get-FileHash -LiteralPath $secondaryBak -Algorithm SHA256).Hash
Get-Item -LiteralPath $primaryBak, $secondaryBak | Select-Object FullName, Length, CreationTime
Write-Output "Primary SHA256:   $hPrimary"
Write-Output "Secondary SHA256: $hSecondary"
Write-Output "Storage Record:   $storageAttestation"
if ($hPrimary -ne $hSecondary) {
    throw "ABORT: SHA-256 mismatch between primary and off-project backup copies!"
}
```

- **Expected output:**
  - `sys.master_files` query exits `0` and lists every RMS data (`ROWS`) and transaction-log (`LOG`) file with its mapped volume and Windows-visible `DiskNumber`.
  - For local external drives: `Windows-visible disk separation check passed; underlying physical storage independence requires operator verification.` plus recorded operator attestation.
  - For UNC shares: `UNC OPERATOR ATTESTATION RECORDED — AUTOMATED PHYSICAL INDEPENDENCE NOT PROVEN.` plus recorded operator attestation.
  - `BACKUP DATABASE successfully processed ...` with `sqlcmd` exit code `0`.
  - Both `$primaryBak` and `$secondaryBak` exist with equal non-zero `Length` and identical `SHA256` hashes, and `$secondaryBak` resides strictly outside `C:\Users\basil\Downloads\RMS\RMS`.
- **Abort condition:** Wrong working directory or missing `outputs/`, unconfigured placeholder path or missing operator attestation, unreachable external directory, `$secondaryBak` at or inside the repository root, any NTFS mount point/junction/reparse point along repository/DB-file/backup paths, `sys.master_files` query failure or missing data/log files, any unavailable RMS database file path, any unmappable local volume or `Get-Partition` / `DiskNumber` failure, local/loopback/DNS-aliased UNC host, UNC host matching an active RMS database file host, unconfirmed UNC share, **any shared Windows-visible disk with the repository or any RMS data/log file** (unconditional abort — no override), non-zero `sqlcmd` exit code, missing or zero-byte file, length mismatch, copy error, or SHA-256 mismatch. **Abort immediately; do not proceed to Stage E or Stage F.**

### Stage E — Verify Both Fresh Backups with `RESTORE VERIFYONLY WITH CHECKSUM`

Verify the integrity of **both** the primary fresh backup and the independent off-project copy before executing any database modification:

```powershell
if ([string]::IsNullOrWhiteSpace($primaryBak) -or [string]::IsNullOrWhiteSpace($secondaryBak)) {
    throw "ABORT: `$primaryBak and `$secondaryBak must be set from Stage D in this same PowerShell session before running Stage E."
}
if ([string]::IsNullOrWhiteSpace($storageAttestation)) {
    throw "ABORT: Stage D `$storageAttestation is missing; confirm Stage D completed cleanly before running Stage E."
}

foreach ($candidate in @($primaryBak, $secondaryBak)) {
    if (-not (Test-Path -LiteralPath $candidate -PathType Leaf) -or (Get-Item -LiteralPath $candidate).Length -le 0) {
        throw "ABORT: Backup file '$candidate' is missing or 0 bytes before RESTORE VERIFYONLY."
    }
    Write-Host "Verifying backup: $candidate"
    $sqlCandidate = $candidate.Replace("'", "''")
    $verOut  = sqlcmd -S "(localdb)\MSSQLLocalDB" -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$sqlCandidate' WITH CHECKSUM;" 2>&1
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
Write-Host "Stage E PASS: Both fresh backup copies passed RESTORE VERIFYONLY WITH CHECKSUM. ($storageAttestation)" -ForegroundColor Green
```

Re-confirm zero active SQL sessions on `RMS` (Stage B query with `$LASTEXITCODE` check) if any delay occurred during backup transfer.

- **Expected output:** `The backup set on file 1 is valid.` for **both** `$primaryBak` and `$secondaryBak`, exit code `0`, alongside the carried-forward `$storageAttestation`.
- **Abort condition:** Missing Stage D variables, missing/zero-byte file, any non-zero `sqlcmd` exit code, verification error, checksum error, or missing `is valid` confirmation on either copy. **Abort immediately; do not proceed to Stage F.**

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

### Stage I — Verify Both Migration History Entries & Idempotent No-Op Re-Run

Verify both rows in `dbo.__EFMigrationsHistory`, capture the full output of a second `--apply-migrations` execution (confirming zero migrations were applied via EF Core's `RelationalEventId.MigrationsNotApplied` / `20405` and absence of `Applying migration` / `20402`), and re-verify `dbo.__EFMigrationsHistory` remains identical after the rerun:

```powershell
$expectedHist = @(
    '20261125205907_InitialRmsSchema|10.0.15',
    '20261126160943_ConvergeRmsSchema|10.0.15'
)

$histOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT MigrationId + '|' + ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;" 2>&1
$sqlExit = $LASTEXITCODE
$histOut | ForEach-Object { Write-Host $_ }
if ($sqlExit -ne 0) {
    throw "ABORT: Stage I migration-history verification sqlcmd failed (exit code $sqlExit)."
}
$histRows = @($histOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($histRows.Count -ne 2 -or $histRows[0] -ne $expectedHist[0] -or $histRows[1] -ne $expectedHist[1]) {
    throw "ABORT: Stage I unexpected __EFMigrationsHistory rows before no-op rerun: $($histRows -join ', ')."
}

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$noopOut  = dotnet run --project RMS-BACKEND -- --apply-migrations 2>&1
$noopExit = $LASTEXITCODE
$noopOut | ForEach-Object { Write-Host $_ }
if ($noopExit -ne 0) {
    throw "ABORT: Stage I no-op --apply-migrations re-run failed (exit code $noopExit)."
}

$noopText = ($noopOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
if ($noopText -match '(?i)Applying migration|\[20402\]') {
    throw "ABORT: Stage I no-op --apply-migrations re-run unexpectedly applied a migration."
}
if ($noopText -notmatch '(?i)No migrations were applied|\[20405\]') {
    throw "ABORT: Stage I no-op --apply-migrations output did not confirm 'No migrations were applied' (EF event 20405)."
}

$histAfterOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT MigrationId + '|' + ProductVersion FROM dbo.__EFMigrationsHistory ORDER BY MigrationId;" 2>&1
$afterExit    = $LASTEXITCODE
if ($afterExit -ne 0) {
    $histAfterOut | ForEach-Object { Write-Host $_ }
    throw "ABORT: Stage I post-rerun migration-history sqlcmd failed (exit code $afterExit)."
}
$histAfterRows = @($histAfterOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($histAfterRows.Count -ne 2 -or $histAfterRows[0] -ne $expectedHist[0] -or $histAfterRows[1] -ne $expectedHist[1]) {
    throw "ABORT: Stage I __EFMigrationsHistory changed after no-op rerun: $($histAfterRows -join ', ')."
}
Write-Host "Stage I PASS: Both migration rows verified and idempotent no-op re-run confirmed (event 20405, zero migrations applied)." -ForegroundColor Green
```

- **Expected output:**
  - `sqlcmd` exits `0` and returns the exact two rows in `dbo.__EFMigrationsHistory` both before and after the re-run.
  - Second `--apply-migrations` exits `0`, does not log `Applying migration` (`20402`), and confirms `No migrations were applied` (`20405`).
- **Abort condition:** Non-zero exit code, missing/extra migration rows, any migration applied during the re-run, or missing no-op confirmation. **Do not reopen writes; investigate or execute Section 2 Recovery Plan.**

### Stage J — Run Read-Only Structural Verifier & Programmatically Verify Post-Adoption State

Stage J enforces **two mandatory, complementary verification layers** while maintenance mode remains active. Both layers must succeed before `$postLog` is written, Stage J reports PASS, or Stage K begins:

1. **Full structural verification (`RmsSchemaVerifier.VerifyConvergedAsync` via `--verify-converged-schema`):**
   - Command: `dotnet run --project RMS-BACKEND -- --verify-converged-schema`
   - **Strictly read-only:** Dispatched before migration, adoption, seeding, and HTTP startup paths in `Program.cs`. Executes only `RmsSchemaVerifier.VerifyConvergedAsync` (22 read-only `SELECT` queries covering all 9 tables, 57 columns, 9 PKs, 12 FKs, 13 check constraints, 3 defaults, 0 computed columns, 2 sequences, 5 trigger bodies, 18 lookup seed rows, `Employees(Code)` uniqueness, the 8 converged indexes, and unknown-object rejection). It **does not** repair, adopt, migrate, seed, or start the HTTP server.
   - **Exit code contract:**
     - `0`: Zero structural verification errors (`VERIFY_CONVERGED_SCHEMA PASS: Converged RMS schema verified (0 structural errors).` on stdout).
     - `1`: Structural verification errors (`VERIFY_CONVERGED_SCHEMA FAIL: ...` on stderr) or database connection/verification error (`VERIFY_CONVERGED_SCHEMA ERROR: ...` on stderr).
     - `2`: Invalid or contradictory CLI arguments (`VERIFY_CONVERGED_SCHEMA FAILED: ...` on stderr; mutually exclusive with `--apply-migrations`, `--adopt-existing-baseline`, `--allow-disposable-database`, `--provision-initial-hr`, `--seed-demo-data`, or any extra argument).
   - **Explicit target configuration required:** Because `--verify-converged-schema` verifies whichever database `ConnectionStrings:DefaultConnection` resolves to, Stage J explicitly configures and validates `ConnectionStrings__DefaultConnection` for `(localdb)\MSSQLLocalDB`, `Database=RMS`, Windows Integrated Security (`Trusted_Connection=True`), and aborts if the target points to any disposable `RMS_EF_Test_*` or non-`RMS` database.
2. **SQL-level data preservation & state parity verification:**
   - Captures the structured post-adoption SQL snapshot and programmatically asserts `ONLINE`, `MULTI_USER`, exact 2 `__EFMigrationsHistory` rows, `UserTables = 10`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 2`, and 100% pre/post equality against Stage C (`$preState`) across all 9 table counts/checksums, both sequence `current_value`s, and `Statuses` identity.

```powershell
# 1. Confirm prerequisite session variables, repository root, outputs directory, and explicit RMS connection target
if ([string]::IsNullOrWhiteSpace($runTs)) {
    throw "ABORT: `$runTs is not set in this PowerShell session. Run Stage C in this same session (or explicitly set `$runTs and reload `$preStatePath) before Stage J."
}
if ($null -eq $preState) {
    if (-not [string]::IsNullOrWhiteSpace($preStatePath) -and (Test-Path -LiteralPath $preStatePath -PathType Leaf)) {
        $loaded   = Get-Content -LiteralPath $preStatePath -Raw | ConvertFrom-Json
        $preState = @{ Meta = @{}; Metrics = @{}; Tables = @{}; Sequences = @{}; Ident = @{} }
        $loaded.Meta.PSObject.Properties      | ForEach-Object { $preState.Meta[$_.Name] = $_.Value }
        $loaded.Metrics.PSObject.Properties   | ForEach-Object { $preState.Metrics[$_.Name] = [int]$_.Value }
        $loaded.Tables.PSObject.Properties    | ForEach-Object { $preState.Tables[$_.Name] = @{ Count = [int]$_.Value.Count; Checksum = [string]$_.Value.Checksum } }
        $loaded.Sequences.PSObject.Properties | ForEach-Object { $preState.Sequences[$_.Name] = [long]$_.Value }
        $loaded.Ident.PSObject.Properties     | ForEach-Object { $preState.Ident[$_.Name] = [long]$_.Value }
    }
    else {
        throw "ABORT: Stage C `$preState (and `$preStatePath) is unavailable. Cannot perform structured pre/post comparison."
    }
}

$expectedRepoRoot = [System.IO.Path]::GetFullPath("C:\Users\basil\Downloads\RMS\RMS").TrimEnd('\')
$currentDir       = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
if (-not $currentDir.Equals($expectedRepoRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not (Test-Path -LiteralPath (Join-Path $currentDir '.git'))) {
    throw "ABORT (FAIL CLOSED): Stage J must run from the RMS Git repository root '$expectedRepoRoot' (current directory: '$currentDir')."
}
$outputsDir = Join-Path $expectedRepoRoot 'outputs'
if (-not (Test-Path -LiteralPath $outputsDir -PathType Container)) {
    throw "ABORT: Expected outputs directory '$outputsDir' does not exist."
}
$postLog = Join-Path $outputsDir "RMS_post_adoption_state_$runTs.txt"

# Explicitly configure and validate the target DefaultConnection (never rely silently on ambient environment variables)
$targetVerifyCs = "Server=(localdb)\MSSQLLocalDB;Database=RMS;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=30"
$csb = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($targetVerifyCs)
if (-not $csb.DataSource.Equals('(localdb)\MSSQLLocalDB', [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $csb.InitialCatalog.Equals('RMS', [System.StringComparison]::Ordinal) -or
    $csb.InitialCatalog.StartsWith('RMS_EF_Test_', [System.StringComparison]::OrdinalIgnoreCase) -or
    -not $csb.IntegratedSecurity -or
    -not [string]::IsNullOrWhiteSpace($csb.UserID) -or
    -not [string]::IsNullOrWhiteSpace($csb.Password)) {
    throw "ABORT (FAIL CLOSED): Verification connection target must be (localdb)\MSSQLLocalDB, Database=RMS, Windows Integrated Security."
}

# 2. Execute mandatory read-only structural verifier (RmsSchemaVerifier.VerifyConvergedAsync)
Write-Host "Running read-only structural verifier against $($csb.DataSource) / Database=$($csb.InitialCatalog) (Integrated Security)..."
$priorEnvDefaultConn = $env:ConnectionStrings__DefaultConnection
$structOut  = $null
$structExit = -1
try {
    $env:ASPNETCORE_ENVIRONMENT               = 'Development'
    $env:ConnectionStrings__DefaultConnection = $targetVerifyCs
    $structOut  = dotnet run --project RMS-BACKEND -- --verify-converged-schema 2>&1
    $structExit = $LASTEXITCODE
}
finally {
    if ($null -eq $priorEnvDefaultConn) {
        Remove-Item Env:\ConnectionStrings__DefaultConnection -ErrorAction SilentlyContinue
    }
    else {
        $env:ConnectionStrings__DefaultConnection = $priorEnvDefaultConn
    }
}

$structOut | ForEach-Object { Write-Host $_ }
if ($structExit -ne 0) {
    throw "ABORT: Stage J read-only structural verifier (--verify-converged-schema) failed (exit code $structExit). Post-adoption log was NOT written. Do NOT reopen writes; inspect diagnostics above or execute Section 2 Recovery Plan."
}
$structText = ($structOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
if ($structText -notmatch 'VERIFY_CONVERGED_SCHEMA PASS') {
    throw "ABORT: Stage J read-only structural verifier exited 0 but did not emit 'VERIFY_CONVERGED_SCHEMA PASS'. Post-adoption log was NOT written."
}
Write-Host "Layer 1/2 PASS: Full structural verification (RmsSchemaVerifier.VerifyConvergedAsync) passed with 0 errors." -ForegroundColor Green

# 3. Capture SQL post-adoption snapshot (data counts, checksums, sequences, identity, constraints, triggers, history)
$postQuery = @"
SET NOCOUNT ON;
SELECT N'META|DatabaseState|' + state_desc FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|UserAccess|' + user_access_desc FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'HIST|' + MigrationId + N'|' + ProductVersion FROM dbo.__EFMigrationsHistory
UNION ALL SELECT N'METRIC|UserTables|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT N'METRIC|DisabledOrUntrustedChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT N'METRIC|DisabledTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT N'METRIC|TotalChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints
UNION ALL SELECT N'METRIC|TotalTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT N'METRIC|ConvergedEmpIndexes|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId')
UNION ALL SELECT N'TABLE|AuthSessions|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.AuthSessions
UNION ALL SELECT N'TABLE|EmployeeLevels|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.EmployeeLevels
UNION ALL SELECT N'TABLE|Employees|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.Employees
UNION ALL SELECT N'TABLE|LoginAttempts|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.LoginAttempts
UNION ALL SELECT N'TABLE|MedicalDocuments|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.MedicalDocuments
UNION ALL SELECT N'TABLE|RequestDecisionAudit|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.RequestDecisionAudit
UNION ALL SELECT N'TABLE|Statuses|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.Statuses
UNION ALL SELECT N'TABLE|Transactions|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.Transactions
UNION ALL SELECT N'TABLE|TransactionTypes|' + CAST(COUNT(*) AS nvarchar(30)) + N'|' + ISNULL(CAST(CHECKSUM_AGG(BINARY_CHECKSUM(*)) AS nvarchar(30)), N'NULL') FROM dbo.TransactionTypes
UNION ALL SELECT N'SEQ|' + name + N'|' + CAST(CAST(current_value AS bigint) AS nvarchar(30)) FROM sys.sequences WHERE is_ms_shipped = 0
UNION ALL SELECT N'IDENT|Statuses|' + ISNULL(CAST(CAST(IDENT_CURRENT(N'dbo.Statuses') AS bigint) AS nvarchar(30)), N'NULL');
"@

$postOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q $postQuery 2>&1
$sqlExit = $LASTEXITCODE
if ($sqlExit -ne 0) {
    $postOut | ForEach-Object { Write-Host $_ }
    throw "ABORT: Stage J post-adoption verification sqlcmd failed (exit code $sqlExit). Post-adoption log was NOT written."
}

$postLines = @($postOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($postLines.Count -eq 0) {
    throw "ABORT: Stage J post-adoption verification returned empty output. Post-adoption log was NOT written."
}

# 4. Validate all Stage C/J metric, row-count, checksum, sequence, identity, and migration-history assertions
$postState = @{
    Meta      = @{}
    History   = @()
    Metrics   = @{}
    Tables    = @{}
    Sequences = @{}
    Ident     = @{}
}

foreach ($line in $postLines) {
    $p = $line -split '\|'
    switch ($p[0]) {
        'META' {
            if ($p.Count -ne 3) { throw "ABORT: Stage J malformed META record '$line'." }
            if ($postState.Meta.ContainsKey($p[1])) { throw "ABORT: Stage J duplicate META key '$($p[1])'." }
            $postState.Meta[$p[1]] = $p[2]
        }
        'HIST' {
            if ($p.Count -ne 3) { throw "ABORT: Stage J malformed HIST record '$line'." }
            $postState.History += "$($p[1])|$($p[2])"
        }
        'METRIC' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') { throw "ABORT: Stage J malformed METRIC record '$line'." }
            if ($postState.Metrics.ContainsKey($p[1])) { throw "ABORT: Stage J duplicate METRIC key '$($p[1])'." }
            $postState.Metrics[$p[1]] = [int]$p[2]
        }
        'TABLE' {
            if ($p.Count -ne 4 -or $p[2] -notmatch '^\d+$' -or ($p[3] -ne 'NULL' -and $p[3] -notmatch '^-?\d+$')) {
                throw "ABORT: Stage J malformed TABLE record '$line'."
            }
            if ($postState.Tables.ContainsKey($p[1])) { throw "ABORT: Stage J duplicate TABLE key '$($p[1])'." }
            $postState.Tables[$p[1]] = @{ Count = [int]$p[2]; Checksum = $p[3] }
        }
        'SEQ' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') { throw "ABORT: Stage J malformed SEQ record '$line'." }
            if ($postState.Sequences.ContainsKey($p[1])) { throw "ABORT: Stage J duplicate SEQ key '$($p[1])'." }
            $postState.Sequences[$p[1]] = [long]$p[2]
        }
        'IDENT' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') { throw "ABORT: Stage J malformed IDENT record '$line'." }
            if ($postState.Ident.ContainsKey($p[1])) { throw "ABORT: Stage J duplicate IDENT key '$($p[1])'." }
            $postState.Ident[$p[1]] = [long]$p[2]
        }
        default {
            throw "ABORT: Stage J unexpected SQL output line '$line'. Post-adoption log was NOT written."
        }
    }
}

$postFailures = @()
if ($postState.Meta['DatabaseState'] -ne 'ONLINE')  { $postFailures += "Expected DatabaseState=ONLINE, got '$($postState.Meta['DatabaseState'])'" }
if ($postState.Meta['UserAccess'] -ne 'MULTI_USER') { $postFailures += "Expected UserAccess=MULTI_USER, got '$($postState.Meta['UserAccess'])'" }

$sortedHist   = @($postState.History | Sort-Object)
$expectedHist = @(
    '20261125205907_InitialRmsSchema|10.0.15',
    '20261126160943_ConvergeRmsSchema|10.0.15'
)
if ($sortedHist.Count -ne 2 -or $sortedHist[0] -ne $expectedHist[0] -or $sortedHist[1] -ne $expectedHist[1]) {
    $postFailures += "Migration history mismatch: expected [$($expectedHist -join ', ')], got [$($sortedHist -join ', ')]"
}

$expectedPostMetrics = [ordered]@{
    UserTables                = ([int]$preState.Metrics['UserTables'] + 1) # 9 application tables + __EFMigrationsHistory = 10
    DisabledOrUntrustedChecks = 0
    DisabledTriggers          = 0
    TotalChecks               = 13
    TotalTriggers             = 5
    ConvergedEmpIndexes       = 2
}
foreach ($k in $expectedPostMetrics.Keys) {
    if (-not $postState.Metrics.ContainsKey($k)) {
        $postFailures += "Missing METRIC.$k"
    }
    elseif ($postState.Metrics[$k] -ne $expectedPostMetrics[$k]) {
        $postFailures += "METRIC.$k expected $($expectedPostMetrics[$k]), got $($postState.Metrics[$k])"
    }
}

foreach ($tbl in @($preState.Tables.Keys | Sort-Object)) {
    if (-not $postState.Tables.ContainsKey($tbl)) {
        $postFailures += "Missing post-adoption TABLE.$tbl record"
        continue
    }
    $preT  = $preState.Tables[$tbl]
    $postT = $postState.Tables[$tbl]
    if ($postT.Count -ne $preT.Count) {
        $postFailures += "TABLE.$tbl row count changed: pre=$($preT.Count), post=$($postT.Count)"
    }
    if ($postT.Checksum -ne $preT.Checksum) {
        $postFailures += "TABLE.$tbl checksum changed: pre=$($preT.Checksum), post=$($postT.Checksum)"
    }
}
if ($postState.Tables.Count -ne $preState.Tables.Count) {
    $postFailures += "Table record count mismatch: pre=$($preState.Tables.Count), post=$($postState.Tables.Count)"
}

foreach ($seq in @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')) {
    if (-not $postState.Sequences.ContainsKey($seq)) {
        $postFailures += "Missing post-adoption SEQ.$seq"
    }
    elseif ($postState.Sequences[$seq] -ne $preState.Sequences[$seq]) {
        $postFailures += "SEQ.$seq current_value changed: pre=$($preState.Sequences[$seq]), post=$($postState.Sequences[$seq])"
    }
}
if ($postState.Sequences.Count -ne $preState.Sequences.Count) {
    $postFailures += "Sequence count mismatch: pre=$($preState.Sequences.Count), post=$($postState.Sequences.Count)"
}

if (-not $postState.Ident.ContainsKey('Statuses')) {
    $postFailures += "Missing post-adoption IDENT.Statuses"
}
elseif ($postState.Ident['Statuses'] -ne $preState.Ident['Statuses']) {
    $postFailures += "IDENT.Statuses changed: pre=$($preState.Ident['Statuses']), post=$($postState.Ident['Statuses'])"
}

if ($postFailures.Count -gt 0) {
    Write-Host "Stage J pre/post comparison failures:" -ForegroundColor Red
    $postFailures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    throw "ABORT: Stage J SQL post-adoption verification failed ($($postFailures.Count) discrepancy/discrepancies). Post-adoption log was NOT written. Do NOT reopen writes; execute Section 2 Recovery Plan."
}

# 5. Write accepted post-adoption log ONLY after BOTH structural verification and SQL assertions succeed
$postText = @(
    "STRUCTURAL_VERIFIER|TARGET=$($csb.DataSource)/$($csb.InitialCatalog)|EXIT=$structExit|RESULT=VERIFY_CONVERGED_SCHEMA PASS"
) + $postLines -join [Environment]::NewLine
Set-Content -LiteralPath $postLog -Value $postText -Encoding UTF8
Write-Host $postText
Write-Host "Layer 2/2 PASS: SQL-level metrics and pre/post data/sequence/identity parity verified." -ForegroundColor Green

# 6. Overall Stage J PASS only after both mandatory layers succeed
Write-Host "Stage J PASS: Both full structural verification (RmsSchemaVerifier.VerifyConvergedAsync) and SQL-level pre/post data verification passed. Log saved to $postLog." -ForegroundColor Green
```

- **Expected output:**
  - Read-only structural verifier (`dotnet run --project RMS-BACKEND -- --verify-converged-schema` against `(localdb)\MSSQLLocalDB` / `Database=RMS`) exits `0` and emits `VERIFY_CONVERGED_SCHEMA PASS: Converged RMS schema verified (0 structural errors).`
  - Every SQL programmatic assertion passes (`ONLINE`, `MULTI_USER`, exact 2 history rows, `UserTables = 10`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 2`, 100% pre/post equality on all 9 table counts/checksums, both sequences, and `Statuses` identity).
  - `$postLog` is written and green `Stage J PASS` prints only after both layers succeed.
- **Abort condition:** Wrong repository root or invalid connection target, non-zero exit code from `--verify-converged-schema` (`1` structural/connection error, `2` invalid/contradictory arguments), missing `VERIFY_CONVERGED_SCHEMA PASS`, missing `$preState`, non-zero `sqlcmd` exit code, malformed output, or any metric/history/table/sequence/identity discrepancy. **Post-adoption log is not written; do not reopen writes; execute Section 2 Recovery Plan.**

### Stage K — Run Application Smoke Tests

1. Start the backend normally (`dotnet run --project RMS-BACKEND`) while keeping external user traffic in maintenance mode, and confirm clean startup with zero EF/SQL exceptions.
2. Verify core read paths (authentication login/me, employee listing, leave balances, transaction history) against the converged database without introducing unwanted test data.
3. Confirm the full isolated automated suites remain green (`dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj` and `npm test` in `FrontEnd/`).

### Stage L — Exit Maintenance Mode & Archive Evidence

1. Disable maintenance mode and reopen normal user/frontend access only after Stages J and K pass cleanly.
2. Archive in the change record:
   - Both verified backup paths (`$primaryBak` and `$secondaryBak`) and their SHA-256 hashes,
   - The operator's explicit **physical storage independence attestation** (`$storageAttestation` and hardware/UNC topology verification notes),
   - `$preLog`, `$preStatePath`, `$postLog`, and all command transcripts.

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
- **Pre-restore abort gate:** If the recovery backup is missing, zero bytes, or fails `RESTORE VERIFYONLY WITH CHECKSUM` (including explicit `is valid` output verification), the script aborts **before** altering `RMS`.
- **Pre-restore `sys.databases` state inspection on `master`:** Inspects `state_desc` and `user_access_desc` **before** attempting `SET SINGLE_USER`:
  - `ONLINE|*`: enters `SINGLE_USER WITH ROLLBACK IMMEDIATE`, then executes `RESTORE DATABASE ... WITH REPLACE, RECOVERY, CHECKSUM`.
  - `RESTORING|*`: skips `SET SINGLE_USER` (which cannot succeed on a `RESTORING` database) and executes `RESTORE DATABASE ... WITH REPLACE, RECOVERY, CHECKSUM` directly.
  - Any other or unknown state (`SUSPECT`, `RECOVERY_PENDING`, `OFFLINE`, `EMERGENCY`, missing): **aborts fail-closed** without executing an automated destructive action and escalates to a DBA.
- **Unconditional `finally` database-state inspection on `master`:** Always inspects `sys.databases` for `[RMS]` from `master` (no flag gating), attempts `ALTER DATABASE [RMS] SET MULTI_USER` whenever `ONLINE|SINGLE_USER` or `ONLINE|RESTRICTED_USER`, and verifies final status.
- **Terminating failure on post-restore / `MULTI_USER` errors:** If `RESTORE` succeeded but `SET MULTI_USER` fails, the final state query fails, or `[RMS]` does not end in `ONLINE|MULTI_USER`, the script raises an unmistakable terminating error, keeps maintenance mode active, and prohibits starting `RMS-BACKEND`.

1. **Confirm maintenance mode is active** and run the Stage A process/port check to confirm zero `RMS-BACKEND` hosts or RMS workers are running.
2. **Execute the hardened `try` / `catch` / `finally` restore script** (all commands connect to `master`; point `$BackupPath` to the verified fresh Stage D backup—`$primaryBak`, or `$secondaryBak` if primary media failed):

```powershell
$ServerInstance = "(localdb)\MSSQLLocalDB"
$DatabaseName   = "RMS"
# Point to the verified fresh Stage D backup ($primaryBak) or independent off-project copy ($secondaryBak).
# NEVER use the earlier Phase 3 test backup (RMS_pre_live_adoption_20261126_191403.bak) unless explicitly authorized after data-loss review.
$BackupPath     = "<path-to-verified-fresh-RMS_live_adoption_backup.bak>"

# 1. Pre-flight abort gate: verify backup file exists, is non-zero, and passes CHECKSUM BEFORE touching RMS
if ([string]::IsNullOrWhiteSpace($BackupPath) -or $BackupPath -match '^<.*>$' -or -not (Test-Path -LiteralPath $BackupPath -PathType Leaf)) {
    throw "RECOVERY ABORTED: Recovery backup file not found or placeholder not replaced ('$BackupPath'). RMS was NOT modified."
}
if ((Get-Item -LiteralPath $BackupPath).Length -le 0) {
    throw "RECOVERY ABORTED: Recovery backup file '$BackupPath' is 0 bytes. RMS was NOT modified."
}
$sqlBackupPath = $BackupPath.Replace("'", "''")

Write-Host "[1/5] Verifying backup integrity with CHECKSUM before touching [$DatabaseName]..."
$verifyOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$sqlBackupPath' WITH CHECKSUM;" 2>&1
$verifyExit = $LASTEXITCODE
$verifyOut | ForEach-Object { Write-Host $_ }
if ($verifyExit -ne 0) {
    Write-Error "RECOVERY ABORTED: RESTORE VERIFYONLY WITH CHECKSUM failed (exit code $verifyExit). [$DatabaseName] was NOT altered."
    throw "Backup verification failed. Retry using the second independent off-project backup copy."
}
$verifyText = ($verifyOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
if ($verifyText -notmatch '(?i)is valid') {
    throw "RECOVERY ABORTED: RESTORE VERIFYONLY output did not confirm a valid backup set. [$DatabaseName] was NOT altered."
}

# 2. Pre-restore state inspection on master BEFORE attempting SINGLE_USER
Write-Host "[2/5] Inspecting pre-restore state of [$DatabaseName] from master..."
$preStateOut  = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
$preStateExit = $LASTEXITCODE
if ($preStateExit -ne 0) {
    $preStateOut | ForEach-Object { Write-Host $_ }
    throw "RECOVERY ABORTED (FAIL CLOSED): Failed to query pre-restore sys.databases state for [$DatabaseName] (exit code $preStateExit)."
}
$preDbState = ($preStateOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
Write-Host "Pre-restore database state: '$preDbState'"
if ($preDbState -notmatch '^(ONLINE|RESTORING)\|') {
    throw "RECOVERY ABORTED (FAIL CLOSED): [$DatabaseName] is in state '$preDbState' (neither ONLINE nor RESTORING). Do NOT run an automated destructive restore; keep maintenance mode ENABLED and escalate to a DBA."
}

$restoreSucceeded     = $false
$finallyFailureReason = $null
try {
    # 3. Enter SINGLE_USER mode ONLY when ONLINE (cannot execute SET SINGLE_USER on an already RESTORING database)
    if ($preDbState -like "ONLINE|*") {
        Write-Host "[3/5] Switching [$DatabaseName] from $preDbState to SINGLE_USER WITH ROLLBACK IMMEDIATE..."
        $suOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;" 2>&1
        $suExit = $LASTEXITCODE
        if ($suExit -ne 0) {
            $suOut | ForEach-Object { Write-Host $_ }
            throw "Failed to set [$DatabaseName] to SINGLE_USER (exit code $suExit)."
        }
    }
    else {
        Write-Host "[3/5] [$DatabaseName] is already in '$preDbState'; skipping SET SINGLE_USER and proceeding directly to RESTORE WITH REPLACE, RECOVERY."
    }

    # 4. Restore database with CHECKSUM and full RECOVERY (connection stays on master)
    Write-Host "[4/5] Restoring [$DatabaseName] from '$BackupPath'..."
    $restoreOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE DATABASE [$DatabaseName] FROM DISK = N'$sqlBackupPath' WITH REPLACE, RECOVERY, CHECKSUM, STATS = 10;" 2>&1
    $restoreExit = $LASTEXITCODE
    $restoreOut | ForEach-Object { Write-Host $_ }
    if ($restoreExit -ne 0) {
        throw "RESTORE DATABASE failed with exit code $restoreExit."
    }

    $restoreSucceeded = $true
    Write-Host "[5/5] RESTORE DATABASE WITH RECOVERY completed."
}
catch {
    Write-Host ""
    Write-Host "================ RECOVERY FAILURE DIAGNOSTICS ================" -ForegroundColor Red
    Write-Host "Error: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "BackupPath: $BackupPath"
    Write-Host "PreRestoreState: $preDbState"
    Write-Host "RestoreSucceeded: $restoreSucceeded"

    Write-Host "--- Current sys.databases state (queried from master) ---"
    $diagStateOut  = sqlcmd -S $ServerInstance -d master -E -b -W -Q "SET NOCOUNT ON; SELECT name, state_desc, user_access_desc, is_read_only FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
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
    $diagHistOut  = sqlcmd -S $ServerInstance -d master -E -b -W -Q "SET NOCOUNT ON; SELECT TOP 5 restore_date, destination_database_name, restore_type, replace, recovery FROM msdb.dbo.restorehistory WHERE destination_database_name = N'$DatabaseName' ORDER BY restore_date DESC;" 2>&1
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
    $stateExit  = $LASTEXITCODE
    if ($stateExit -ne 0) {
        $stateLines | ForEach-Object { Write-Host $_ }
        $finallyFailureReason = "Failed to query [$DatabaseName] state from master in finally (exit code $stateExit)."
        Write-Error "[finally] CRITICAL: $finallyFailureReason Keep maintenance mode ENABLED, do NOT start RMS-BACKEND, and escalate to DBA."
    }
    else {
        $dbState = ($stateLines | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
        Write-Host "[finally] Observed database state: $dbState"

        if ($dbState -like "ONLINE|*") {
            if ($dbState -in @("ONLINE|SINGLE_USER", "ONLINE|RESTRICTED_USER")) {
                Write-Host "[finally] [$DatabaseName] is $dbState; attempting ALTER DATABASE [$DatabaseName] SET MULTI_USER from master..."
                $muOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET MULTI_USER;" 2>&1
                $muExit = $LASTEXITCODE
                if ($muExit -ne 0) {
                    $finallyFailureReason = "Failed to return [$DatabaseName] from $dbState to MULTI_USER (exit code $muExit)."
                    Write-Error "[finally] CRITICAL: $finallyFailureReason Keep maintenance mode ENABLED, do NOT start RMS-BACKEND, and escalate to DBA."
                    $muOut | ForEach-Object { Write-Host $_ }
                }
                else {
                    Write-Host "[finally] [$DatabaseName] access mode restored to ONLINE | MULTI_USER." -ForegroundColor Green
                }
            }
            else {
                Write-Host "[finally] [$DatabaseName] is ONLINE | MULTI_USER." -ForegroundColor Green
            }
        }
        elseif ($dbState -match '^(RESTORING|RECOVERY_PENDING|SUSPECT)\|') {
            $finallyFailureReason = "[$DatabaseName] is in non-ONLINE state '$dbState'."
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
            $finallyFailureReason = "Unexpected or unavailable database state '$dbState' for [$DatabaseName]."
            Write-Error "[finally] CRITICAL: $finallyFailureReason Recovery did NOT succeed. Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
        }
    }

    Write-Host "[finally] Verifying final database status (queried from master):"
    $finalOut  = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc + '|' + CAST(is_read_only AS nvarchar(1)) FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $finalExit = $LASTEXITCODE
    $finalOut | ForEach-Object { Write-Host $_ }
    if ($finalExit -ne 0) {
        if ($null -eq $finallyFailureReason) {
            $finallyFailureReason = "Final sys.databases status query failed (exit code $finalExit)."
        }
        Write-Error "[finally] CRITICAL: Final sys.databases status query failed (exit code $finalExit). Recovery status is UNKNOWN - keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
    }
    else {
        $finalState = ($finalOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
        if ($finalState -ne 'ONLINE|MULTI_USER|0') {
            if ($null -eq $finallyFailureReason) {
                $finallyFailureReason = "Final database state is '$finalState' (expected 'ONLINE|MULTI_USER|0')."
            }
            Write-Error "[finally] CRITICAL: Final database state is '$finalState' (expected ONLINE|MULTI_USER|0). Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
        }
    }

    # If try succeeded (no prior exception being propagated), convert any finally/MULTI_USER/final-state failure into a terminating error
    if ($restoreSucceeded -and $null -ne $finallyFailureReason) {
        throw "RECOVERY FAILED (POST-RESTORE VERIFICATION / MULTI_USER ERROR): $finallyFailureReason Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
    }
}
```

3. **Verify the restored `RMS` database:**
   - Confirm final output reported `ONLINE|MULTI_USER|0`.
   - Re-run the Stage C pre-adoption assertion script and confirm `EFHistory = NULL`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, and 100% parity with the original Stage C baseline (`$preLog`).
4. **Reopen the application:** Start `RMS-BACKEND`, confirm clean startup and smoke-test core read endpoints, exit maintenance mode, and log the rollback outcome and root cause before scheduling any retry.
