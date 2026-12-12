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
   - Post-adoption state deviates from Stage C on any table row count, versioned SHA-256 table fingerprint (`RMS-FP-v2`), schema fingerprint, sequence `current_value`, or `Statuses` identity value, or shows unexpected DDL changes beyond `dbo.__EFMigrationsHistory`, `IX_Employees_DepartmentID`, and `IX_Employees_ManagerId`, or any disabled/untrusted check constraint or disabled trigger. (Legacy `RMS-FP-v1` baselines are superseded and unsuitable for live adoption verification and must never be reused or compared against `RMS-FP-v2`.)
5. **Missing, shared-disk, or unverified independent backup:** Either the fresh post-quiesce primary backup or the second independent off-project backup copy is missing, has not passed `RESTORE VERIFYONLY WITH CHECKSUM` in the current change window, shares a Windows-visible disk with the repository or any RMS data/log file, involves an unsupported mount point/junction/reparse point or unmappable volume, lacks explicit operator physical-storage independence attestation in the change record, or attempts to rely only on the earlier Phase 3 test backup (`RMS_pre_live_adoption_20261126_191403.bak`).

---

## 1. Live Adoption Runbook (Stages A–L)

### Session Continuity Requirement

- Execute **all Stages A–L sequentially in the SAME elevated Administrator PowerShell session** from the repository root (`C:\Users\basil\Downloads\RMS\RMS`) on the approved branch (`codex/rms-schema-convergence`).
- Stages share in-session variables (`$ingressIsolationRecord`, `$sessionQuery`, `$runTs`, `$preLog`, `$preStatePath`, `$preState`, `$primaryBak`, `$secondaryBak`, `$hPrimary`, `$hSecondary`, `$backupManifestPath`, `$postLog`, `$storageAttestation`, `$env:ASPNETCORE_ENVIRONMENT`).
- If a shell restarts mid-window, **do not continue blindly**: re-verify Stages A–B and explicitly reconstruct any required variables (or reload `$preStatePath` and `$backupManifestPath`) before resuming. Each dependent stage checks its prerequisite variables and fails closed if they are missing.

### Stage A — Enable External Maintenance Isolation & Stop All Application Write Processes

> **CRITICAL OPERATIONAL PREREQUISITE (NO BUILT-IN MAINTENANCE MIDDLEWARE):** `RMS-BACKEND/Program.cs` has **no built-in maintenance-mode middleware or write-block switch**. External traffic isolation MUST be enforced outside the application throughout **Stages A–K** (including Stage K when `RMS-BACKEND` is started for smoke testing). A PowerShell variable or written checklist does **not** independently prove network behavior: the actual external probe is an **operator-observed control** that must be executed from an independent external client, documented, and archived.

1. **Configure and verify external traffic isolation (Stage A — Pre-Adoption Gate, BEFORE stopping processes or starting adoption):**
   - **Identify actual ingress architecture (operator-specific prerequisite):** Document the real public ingress path and direct backend network exposure in the target environment (e.g., reverse proxy, API gateway, load balancer, host firewall, network firewall, or equivalent). Do **not** assume or invent infrastructure, host addresses, or firewall rules not present in your deployment.
   - **Record exact isolation control & rule identity:** Capture the exact external isolation control, policy, or rule ID applied.
   - **Configure isolation on BOTH paths:**
     1. **Public gateway / reverse proxy:** Block normal external user traffic.
     2. **Direct backend listener:** Configure the isolation policy/rule blocking direct external network access to the `RMS-BACKEND` listener ports (`5190` HTTP, `7167` HTTPS, and any operator-configured custom ports).
   - **Allow only the authorized operator source:** Permit only the explicitly authorized operator workstation/local test path required for Stage K.1 read-only verification. Keep Phase K.2 (`POST /api/auth/login`, `POST /api/auth/logout`) separately authorized because it writes to SQL Server.
   - **Verify Stage A isolation honestly (do NOT misinterpret a stopped backend as firewall proof):**
     - Verify **public gateway / reverse proxy** isolation from an **independent external client / separate network path** (NOT solely `localhost`) and record the observed result and UTC timestamp.
     - Verify that the **direct backend listener isolation policy/rule** is configured and active in the external control plane.
     - **CRITICAL:** Do **not** claim that a failed connection or connection-refused error against a stopped `RMS-BACKEND` process proves firewall or network isolation. Definitive proof that the direct backend listener remains externally blocked while listening is mandatory in **Stage K immediately after backend startup and before any smoke testing**.
   - **Record structured external-isolation evidence (`$ingressIsolationRecord` / change-record checklist):** Complete the Stage A fields below before leaving Stage A (Stage K and Stage L append to this same record; do not overwrite Stage A fields):

   | External Isolation Evidence Field | Required Operator Record |
   | --- | --- |
   | **Ingress architecture** | Actual environment topology (gateway/proxy/LB/firewall — do not invent) |
   | **Exact control or rule identity** | Control plane, policy/rule name or ID blocking public + direct paths |
   | **Public gateway target** | Public hostname / URL / VIP tested |
   | **Direct backend host/listener & custom ports** | Host/interface + ports (`5190`, `7167`, and any configured custom ports) |
   | **Authorized operator source** | Explicit operator workstation / local test path permitted for Stage K |
   | **Independent external test client / network path** | Separate external host/network used to probe isolation (not `localhost`) |
   | **Stage A observation & UTC timestamp** | Public gateway external probe result + direct-listener policy verification + UTC timestamp (explicitly noting backend stopped — not firewall proof for direct port) |
   | **Stage K post-startup observation & UTC timestamp** | Populated in Stage K *after* `RMS-BACKEND` starts and *before* smoke tests: fresh independent external probe of BOTH public gateway and active direct backend listener + UTC timestamp |
   | **Test outcome & operator identity** | `PASS` / `FAIL`, operator name & role |
   | **Stage L reopen authorization** | Approver name/role, explicit authorization (`Yes`/`No`), and exact UTC timestamp traffic was reopened |

   - **Fail-closed abort gate:** If the actual ingress identity, external isolation control configuration, or independent external verification is missing, **ABORT immediately and prohibit starting `RMS-BACKEND` or proceeding past Stage A.**
   - Maintain this external isolation uninterrupted throughout **Stages A–K**; remove it **only in Stage L** after Stage A evidence, Stage K post-startup evidence, all verification gates, and explicit approver authorization are recorded.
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

# Fail-closed listener check for RMS backend (launchSettings.json: 5190 HTTP, 7167 HTTPS) and Vite (5173 dev, 4173 preview)
Write-Host "=== Listening RMS Backend & Frontend Ports (5173, 4173, 5190, 7167) - Fail Closed ==="
$watchedPorts = @(5173, 4173, 5190, 7167)
try {
    $allTcpListeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop)
}
catch {
    throw "ABORT (FAIL CLOSED): Get-NetTCPConnection -State Listen failed ($($_.Exception.Message)). Do NOT assume zero active listeners; resolve network-query permissions/cmdlet availability and re-run Stage A."
}

$rmsListeners = @()
foreach ($conn in @($allTcpListeners | Where-Object { $_.LocalPort -in $watchedPorts })) {
    $procName = '<UNRESOLVABLE_PID>'
    try {
        $pObj = Get-Process -Id $conn.OwningProcess -ErrorAction Stop
        if (-not [string]::IsNullOrWhiteSpace($pObj.ProcessName)) {
            $procName = $pObj.ProcessName
        }
    }
    catch {
        $procName = '<UNRESOLVABLE_PID>'
    }
    $rmsListeners += [PSCustomObject]@{
        LocalAddress  = $conn.LocalAddress
        LocalPort     = $conn.LocalPort
        OwningProcess = $conn.OwningProcess
        ProcessName   = $procName
    }
}

$rmsListeners | Format-Table -AutoSize
if ($rmsListeners.Count -gt 0) {
    throw "ABORT: $($rmsListeners.Count) active listener(s) detected on RMS frontend/backend ports ($($watchedPorts -join ', ')). Stop the owning process(es) and re-run Stage A."
}
Write-Host "Stage A PASS: 0 detected RMS writer blockers, 0 uninspectable processes, and Get-NetTCPConnection succeeded with 0 listeners on ports $($watchedPorts -join ', ')." -ForegroundColor Green
```

- **Known limitation (not exhaustive):** Because `Win32_Process` does not expose working directories, automatic command-line matching is **not exhaustive** for a frontend Vite dev server (`FrontEnd/package.json`: `"dev": "vite"`, `"preview": "vite preview"`) or a `dotnet run` command launched with relative arguments from inside `RMS-BACKEND`. The fail-closed listener check (`Get-NetTCPConnection -State Listen -ErrorAction Stop`) on ports `5173` (Vite dev), `4173` (Vite preview), `5190` (`launchSettings.json` HTTP), and `7167` (`launchSettings.json` HTTPS) plus manual review of any custom ports and remaining `node.exe` / `dotnet.exe` processes is mandatory before leaving Stage A.
- **Expected output:** `RMS blocker count: 0`, `Uninspectable count: 0`, `Get-NetTCPConnection` completes without error and reports zero listeners on `5173`, `4173`, `5190`, `7167`, and manual review confirms zero RMS frontend dev proxies or custom-port hosts.
- **Abort condition:** Any `RMS-BACKEND Host`, `Known RMS Worker / Scheduler`, or `Known RMS Frontend Dev Proxy` process remains running, `Get-NetTCPConnection` fails or is unavailable, any listener exists on `5173`/`4173`/`5190`/`7167`, **or** process enumeration/metadata inspection fails (`Uninspectable count > 0`). **Abort before Stage B.**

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

### Stage C — Capture & Programmatically Validate Pre-Adoption Database State (`RMS-FP-v2` Lossless SHA-256 Fingerprints)

With all writes quiesced and zero active sessions confirmed, Stage C captures:
1. Structured SQL metadata, schema-health metrics, sequences, and `Statuses` identity via `sqlcmd -b`.
2. **Deterministic, lossless, chunk-independent, streaming SHA-256 table fingerprints (`RMS-FP-v2`)** for all 9 RMS tables using `System.Data.SqlClient.SqlDataReader` (`CommandBehavior.SequentialAccess`) and `System.Security.Cryptography.IncrementalHash` (`SHA256`):
   - **Supersedes `RMS-FP-v1`:** `RMS-FP-v1` is superseded and unsuitable for live adoption verification (due to lossy `SqlDataReader.GetString()` / replacement-fallback UTF-8 encoding on unpaired UTF-16 surrogates, delimiter-joined metadata, and chunk-boundary-dependent binary hashing). Never reuse an `RMS-FP-v1` baseline or compare `RMS-FP-v1` against `RMS-FP-v2`.
   - **Lossless SQL character storage bytes:** All `nvarchar`, `nchar`, `varchar`, and `char` columns are projected via server-quoted `CONVERT(varbinary(max), <QUOTENAME(col)>)` paired with `CAST(DATALENGTH(CONVERT(varbinary(max), <QUOTENAME(col)>)) AS bigint)` and read via `SqlDataReader.GetBytes()`—**zero `SqlDataReader.GetString()` calls** are used for actual string column values. Unpaired UTF-16 surrogates, embedded NULs, Arabic/non-ASCII text, empty strings, and `NULL` all preserve their exact SQL storage bytes without normalization.
   - **Unambiguous, delimiter-free metadata framing:** Domain/version (`RMS-FP-v2`), schema (`dbo`), table name, column count, every column's metadata (ordinal, length-prefixed name, SQL type, max_length, precision, scale, nullability, collation), and every primary-key column (PK count, key ordinal, column ordinal, independently length-prefixed name) are encoded with explicit 1-byte tags, fixed-width big-endian integers, and 8-byte length prefixes via strict exception-throwing UTF-8 (`UTF8Encoding($false, $true)`)—zero pipe or comma delimiters—shared identically between `SchemaSha256` and `Sha256`.
   - **Chunk-boundary-independent binary streaming (`Write-RmsFpBinaryStream`):** Writes `1B type tag + 8B BE total logical byte length + raw payload bytes` using a bounded buffer without hashing individual read-chunk lengths; fails closed on premature EOF, short/overflow read anomalies, or undeclared trailing bytes.
   - **Exact typed numeric/date/guid framing:** Preserves lossless `DateTimeOffset` (`UtcTicks` + signed `int16` offset minutes), exact `SqlDecimal` (`Precision`, `Scale`, `IsPositive`, 4 big-endian words—never `double`), `DateTime.Ticks` for `datetime2`/`date`/`datetime`, 16 raw bytes for `uniqueidentifier`, big-endian integer/bit types, distinct typed `NULL` tags (`0x20`), row markers (`0x10`/`0x11`), and row-count footer (`0xFF`).
   - Fails closed on any unsupported SQL data type, missing/duplicate/non-consecutive PK metadata, non-lossless identifier, read failure, or missing/extra table—never falling back to weak checksums.
   - Provides strong cryptographic change detection (not a mathematical claim of collision impossibility).
3. **Fail-closed atomic evidence persistence (`Save-VerifiedEvidenceFile`):** writes `$preLog` and `$preStatePath` via `.incomplete.tmp` staging files with strict UTF-8 and `-ErrorAction Stop`, prevents overwriting existing evidence, verifies non-zero size and exact UTF-8 readback (plus full JSON deserialization verification of `FingerprintVersion`, `RowCount`, `ColumnCount`, `Sha256`, `SchemaSha256`, sequences, and `Statuses` identity for `$preStatePath`), and atomically renames only after verification succeeds.

*(The shared `RMS-FP-v2` functions `Get-RmsAllTableFingerprints` and `Save-VerifiedEvidenceFile` defined here are reused verbatim by Stage J to guarantee identical serialization and evidence validation.)*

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

$script:RmsFingerprintVersion = 'RMS-FP-v2'
$script:RmsStrictUtf8         = New-Object System.Text.UTF8Encoding($false, $true)
$script:RmsExpectedTableColumns = [ordered]@{
    AuthSessions         = 6
    EmployeeLevels       = 3
    Employees            = 10
    LoginAttempts        = 3
    MedicalDocuments     = 9
    RequestDecisionAudit = 8
    Statuses             = 3
    Transactions         = 11
    TransactionTypes     = 4
}

function Write-RmsFpBeInt16 {
    param([System.Security.Cryptography.IncrementalHash]$Hasher, [int16]$Value)
    $b = [BitConverter]::GetBytes($Value)
    if ([BitConverter]::IsLittleEndian) { [Array]::Reverse($b) }
    $Hasher.AppendData($b)
}

function Write-RmsFpBeInt32 {
    param([System.Security.Cryptography.IncrementalHash]$Hasher, [int]$Value)
    $b = [BitConverter]::GetBytes($Value)
    if ([BitConverter]::IsLittleEndian) { [Array]::Reverse($b) }
    $Hasher.AppendData($b)
}

function Write-RmsFpBeInt64 {
    param([System.Security.Cryptography.IncrementalHash]$Hasher, [int64]$Value)
    $b = [BitConverter]::GetBytes($Value)
    if ([BitConverter]::IsLittleEndian) { [Array]::Reverse($b) }
    $Hasher.AppendData($b)
}

function Write-RmsFpFrameBytes {
    param([System.Security.Cryptography.IncrementalHash]$Hasher, [byte]$Tag, [byte[]]$Bytes)
    $Hasher.AppendData([byte[]]@($Tag))
    Write-RmsFpBeInt64 -Hasher $Hasher -Value ([int64]$Bytes.LongLength)
    if ($Bytes.Length -gt 0) { $Hasher.AppendData($Bytes) }
}

function Write-RmsFpFrameStrictUtf8 {
    param([System.Security.Cryptography.IncrementalHash]$Hasher, [byte]$Tag, [string]$Text)
    if ($null -eq $Text) {
        throw "ABORT (FAIL CLOSED): Refusing to frame null metadata text under tag 0x$($Tag.ToString('X2'))."
    }
    $bytes = $script:RmsStrictUtf8.GetBytes($Text)
    Write-RmsFpFrameBytes -Hasher $Hasher -Tag $Tag -Bytes $bytes
}

function Assert-RmsLosslessIdentifier {
    param(
        [Parameter(Mandatory = $true)][string]$Identifier,
        [Parameter(Mandatory = $true)][byte[]]$RawUtf16LeBytes,
        [Parameter(Mandatory = $true)][string]$Context
    )
    if ([string]::IsNullOrEmpty($Identifier) -or $null -eq $RawUtf16LeBytes -or $RawUtf16LeBytes.Length -eq 0) {
        throw "ABORT (FAIL CLOSED): Empty metadata identifier detected for $Context."
    }
    if (($RawUtf16LeBytes.Length % 2) -ne 0) {
        throw "ABORT (FAIL CLOSED): Odd UTF-16LE byte length ($($RawUtf16LeBytes.Length)) for identifier '$Identifier' ($Context)."
    }
    $unitCount = $RawUtf16LeBytes.Length / 2
    if ($Identifier.Length -ne $unitCount) {
        throw "ABORT (FAIL CLOSED): Identifier code-unit length mismatch for $Context (string=$($Identifier.Length), raw=$unitCount)."
    }
    for ($u = 0; $u -lt $unitCount; $u++) {
        $lo = [int]$RawUtf16LeBytes[2 * $u]
        $hi = [int]$RawUtf16LeBytes[(2 * $u) + 1]
        $rawUnit = $lo -bor ($hi -shl 8)
        $strUnit = [int]$Identifier[$u]
        if ($rawUnit -ne $strUnit) {
            throw "ABORT (FAIL CLOSED): Lossy SQL metadata identifier conversion detected for $Context at code unit $u."
        }
        if ($rawUnit -ge 0xD800 -and $rawUnit -le 0xDBFF) {
            if (($u + 1) -ge $unitCount) {
                throw "ABORT (FAIL CLOSED): Unpaired high surrogate in metadata identifier for $Context."
            }
            $nLo = [int]$RawUtf16LeBytes[2 * ($u + 1)]
            $nHi = [int]$RawUtf16LeBytes[(2 * ($u + 1)) + 1]
            $nextUnit = $nLo -bor ($nHi -shl 8)
            if ($nextUnit -lt 0xDC00 -or $nextUnit -gt 0xDFFF) {
                throw "ABORT (FAIL CLOSED): Unpaired high surrogate in metadata identifier for $Context."
            }
            $u++
        }
        elseif ($rawUnit -ge 0xDC00 -and $rawUnit -le 0xDFFF) {
            throw "ABORT (FAIL CLOSED): Unpaired low surrogate in metadata identifier for $Context."
        }
    }
    [void]$script:RmsStrictUtf8.GetBytes($Identifier)
}

function Write-RmsFpMetadata {
    param(
        [Parameter(Mandatory = $true)][System.Security.Cryptography.IncrementalHash]$Hasher,
        [Parameter(Mandatory = $true)][string]$SchemaName,
        [Parameter(Mandatory = $true)][string]$TableName,
        [Parameter(Mandatory = $true)][object[]]$Columns,
        [Parameter(Mandatory = $true)][object[]]$PkColumns
    )
    # Table metadata header (all fields independently framed; zero delimiters)
    Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x01 -Text $script:RmsFingerprintVersion
    Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x02 -Text $SchemaName
    Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x03 -Text $TableName
    $Hasher.AppendData([byte[]]@(0x04))
    Write-RmsFpBeInt32 -Hasher $Hasher -Value $Columns.Count

    # Ordered column metadata (column_id ASC)
    foreach ($col in $Columns) {
        $Hasher.AppendData([byte[]]@(0x05))
        $Hasher.AppendData([byte[]]@(0x06))
        Write-RmsFpBeInt32 -Hasher $Hasher -Value $col.ColumnId
        Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x07 -Text $col.Name
        Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x08 -Text $col.SqlType
        $Hasher.AppendData([byte[]]@(0x09))
        Write-RmsFpBeInt16 -Hasher $Hasher -Value $col.MaxLength
        $Hasher.AppendData([byte[]]@(0x0A, $col.Precision))
        $Hasher.AppendData([byte[]]@(0x0B, $col.Scale))
        $nullByte = if ($col.IsNullable) { [byte]1 } else { [byte]0 }
        $Hasher.AppendData([byte[]]@(0x0C, $nullByte))
        if ($null -eq $col.CollationName) {
            $Hasher.AppendData([byte[]]@(0x0D, 0x00))
        }
        else {
            $Hasher.AppendData([byte[]]@(0x0D, 0x01))
            Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x0D -Text $col.CollationName
        }
        $Hasher.AppendData([byte[]]@(0x0E))
    }

    # Ordered primary-key metadata (key_ordinal ASC; every key component independently framed)
    $Hasher.AppendData([byte[]]@(0x0F))
    Write-RmsFpBeInt32 -Hasher $Hasher -Value $PkColumns.Count
    foreach ($pk in $PkColumns) {
        $Hasher.AppendData([byte[]]@(0x12))
        $Hasher.AppendData([byte[]]@(0x13))
        Write-RmsFpBeInt32 -Hasher $Hasher -Value $pk.KeyOrdinal
        $Hasher.AppendData([byte[]]@(0x14))
        Write-RmsFpBeInt32 -Hasher $Hasher -Value $pk.ColumnId
        Write-RmsFpFrameStrictUtf8 -Hasher $Hasher -Tag 0x15 -Text $pk.Name
        $Hasher.AppendData([byte[]]@(0x16))
    }

    # Schema metadata end marker
    $Hasher.AppendData([byte[]]@(0x17))
}

function Write-RmsFpBinaryStream {
    param(
        [Parameter(Mandatory = $true)][System.Security.Cryptography.IncrementalHash]$Hasher,
        [Parameter(Mandatory = $true)][byte]$Tag,
        [Parameter(Mandatory = $true)][int64]$DeclaredLength,
        [Parameter(Mandatory = $true)][scriptblock]$ReadChunk,
        [Parameter(Mandatory = $true)][byte[]]$Buffer,
        [Parameter(Mandatory = $true)][string]$Context
    )
    if ($DeclaredLength -lt 0) {
        throw "ABORT (FAIL CLOSED): Negative declared byte length ($DeclaredLength) for $Context."
    }
    if ($null -eq $Buffer -or $Buffer.Length -le 0) {
        throw "ABORT (FAIL CLOSED): Invalid streaming buffer for $Context."
    }

    # Frame type tag + fixed 8-byte big-endian total logical byte length (never hash chunk lengths)
    $Hasher.AppendData([byte[]]@($Tag))
    Write-RmsFpBeInt64 -Hasher $Hasher -Value $DeclaredLength

    [int64]$offset = 0
    while ($offset -lt $DeclaredLength) {
        $remaining = $DeclaredLength - $offset
        $toRead = if ($remaining -lt [int64]$Buffer.Length) { [int]$remaining } else { $Buffer.Length }
        $bytesRead = [int](& $ReadChunk $offset $Buffer $toRead)
        if ($bytesRead -le 0) {
            throw "ABORT (FAIL CLOSED): Premature end-of-stream reading $Context (read $offset of $DeclaredLength declared bytes; chunk returned $bytesRead)."
        }
        if ($bytesRead -gt $toRead) {
            throw "ABORT (FAIL CLOSED): Stream reader returned $bytesRead bytes exceeding requested $toRead bytes for $Context."
        }
        $Hasher.AppendData($Buffer, 0, $bytesRead)
        $offset += $bytesRead
    }

    # Verify clean zero-byte EOF beyond DeclaredLength (reject both undeclared trailing bytes and negative sentinel values)
    $probeBuf = New-Object byte[] 1
    $extraRead = [int](& $ReadChunk $offset $probeBuf 1)
    if ($extraRead -ne 0) {
        throw "ABORT (FAIL CLOSED): Stream reader EOF probe returned unexpected non-zero count ($extraRead) past $DeclaredLength for $Context."
    }
}

function Get-RmsTableFingerprint {
    param(
        [Parameter(Mandatory = $true)][System.Data.SqlClient.SqlConnection]$Connection,
        [Parameter(Mandatory = $true)][string]$TableName,
        [int]$BufferSize = 65536
    )

    if ($TableName -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') {
        throw "ABORT (FAIL CLOSED): Invalid table identifier '$TableName'."
    }
    if ($BufferSize -le 0) {
        throw "ABORT (FAIL CLOSED): BufferSize must be positive (got $BufferSize)."
    }

    # Verify table exists in dbo and retrieve SQL Server QUOTENAME(t.name)
    $quotedTable = $null
    $tblCmd = $Connection.CreateCommand()
    try {
        $tblCmd.CommandText = @"
SELECT t.name, QUOTENAME(t.name) AS quoted_name, CONVERT(varbinary(max), t.name) AS name_utf16
FROM sys.tables t
WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name = @tbl;
"@
        $null = $tblCmd.Parameters.Add('@tbl', [System.Data.SqlDbType]::NVarChar, 128)
        $tblCmd.Parameters['@tbl'].Value = $TableName
        $r = $tblCmd.ExecuteReader()
        try {
            if (-not $r.Read()) {
                throw "ABORT (FAIL CLOSED): Table dbo.$TableName was not found in sys.tables."
            }
            $dbTblName   = $r.GetString(0)
            $quotedTable = $r.GetString(1)
            $tblRawBytes = $r.GetSqlBinary(2).Value
            Assert-RmsLosslessIdentifier -Identifier $dbTblName -RawUtf16LeBytes $tblRawBytes -Context "dbo.$TableName"
            if ($r.Read()) {
                throw "ABORT (FAIL CLOSED): Duplicate sys.tables match for dbo.$TableName."
            }
        }
        finally { $r.Dispose() }
    }
    finally { $tblCmd.Dispose() }

    # Load exact ordered column metadata (column_id ASC) including collation and QUOTENAME
    $columns   = @()
    $colIdSet  = [System.Collections.Generic.HashSet[int]]::new()
    $prevColId = 0
    $colCmd = $Connection.CreateCommand()
    try {
        $colCmd.CommandText = @"
SELECT c.column_id,
       c.name,
       QUOTENAME(c.name) AS quoted_name,
       CONVERT(varbinary(max), c.name) AS name_utf16,
       tp.name AS sql_type,
       c.max_length,
       c.precision,
       c.scale,
       c.is_nullable,
       c.collation_name
FROM sys.tables t
JOIN sys.columns c ON c.object_id = t.object_id
JOIN sys.types tp ON tp.user_type_id = c.user_type_id
WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name = @tbl
ORDER BY c.column_id ASC;
"@
        $null = $colCmd.Parameters.Add('@tbl', [System.Data.SqlDbType]::NVarChar, 128)
        $colCmd.Parameters['@tbl'].Value = $TableName
        $r = $colCmd.ExecuteReader()
        try {
            while ($r.Read()) {
                $colId      = $r.GetInt32(0)
                $colName    = $r.GetString(1)
                $quotedName = $r.GetString(2)
                $rawName    = $r.GetSqlBinary(3).Value
                $sqlType    = $r.GetString(4).ToLowerInvariant()
                $maxLen     = $r.GetInt16(5)
                $prec       = $r.GetByte(6)
                $scale      = $r.GetByte(7)
                $isNull     = $r.GetBoolean(8)
                $collation  = if ($r.IsDBNull(9)) { $null } else { $r.GetString(9) }

                if ($colId -le $prevColId -or -not $colIdSet.Add($colId)) {
                    throw "ABORT (FAIL CLOSED): Non-monotonic or duplicate column_id $colId on dbo.$TableName."
                }
                $prevColId = $colId
                Assert-RmsLosslessIdentifier -Identifier $colName -RawUtf16LeBytes $rawName -Context "dbo.$TableName column_id=$colId"
                if ([string]::IsNullOrWhiteSpace($quotedName)) {
                    throw "ABORT (FAIL CLOSED): Empty QUOTENAME for dbo.$TableName column_id=$colId."
                }
                if ($null -ne $collation) {
                    [void]$script:RmsStrictUtf8.GetBytes($collation)
                }

                $columns += [PSCustomObject]@{
                    ColumnId      = $colId
                    Name          = $colName
                    QuotedName    = $quotedName
                    SqlType       = $sqlType
                    MaxLength     = $maxLen
                    Precision     = $prec
                    Scale         = $scale
                    IsNullable    = $isNull
                    CollationName = $collation
                    LenOrdinal    = -1
                    ValOrdinal    = -1
                }
            }
        }
        finally { $r.Dispose() }
    }
    finally { $colCmd.Dispose() }

    if ($columns.Count -eq 0) {
        throw "ABORT (FAIL CLOSED): No columns found for dbo.$TableName."
    }

    # Load exact ordered primary-key metadata (key_ordinal ASC, strictly consecutive 1..N)
    $pkColumns  = @()
    $pkOrdinals = [System.Collections.Generic.HashSet[int]]::new()
    $pkCmd = $Connection.CreateCommand()
    try {
        $pkCmd.CommandText = @"
SELECT ic.key_ordinal,
       c.column_id,
       c.name,
       QUOTENAME(c.name) AS quoted_name,
       CONVERT(varbinary(max), c.name) AS name_utf16
FROM sys.tables t
JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE t.schema_id = SCHEMA_ID(N'dbo') AND t.name = @tbl
ORDER BY ic.key_ordinal ASC;
"@
        $null = $pkCmd.Parameters.Add('@tbl', [System.Data.SqlDbType]::NVarChar, 128)
        $pkCmd.Parameters['@tbl'].Value = $TableName
        $r = $pkCmd.ExecuteReader()
        try {
            $expectedOrd = 1
            while ($r.Read()) {
                $ord        = [int]$r.GetByte(0)
                $pkColId    = $r.GetInt32(1)
                $pkName     = $r.GetString(2)
                $pkQuoted   = $r.GetString(3)
                $pkRawBytes = $r.GetSqlBinary(4).Value

                if (-not $pkOrdinals.Add($ord) -or $ord -ne $expectedOrd) {
                    throw "ABORT (FAIL CLOSED): Invalid or non-consecutive primary-key ordinal $ord (expected $expectedOrd) on dbo.$TableName."
                }
                if (-not $colIdSet.Contains($pkColId)) {
                    throw "ABORT (FAIL CLOSED): Primary-key column_id $pkColId not present in column list for dbo.$TableName."
                }
                Assert-RmsLosslessIdentifier -Identifier $pkName -RawUtf16LeBytes $pkRawBytes -Context "dbo.$TableName PK ordinal=$ord"
                if ([string]::IsNullOrWhiteSpace($pkQuoted)) {
                    throw "ABORT (FAIL CLOSED): Empty QUOTENAME for dbo.$TableName PK ordinal=$ord."
                }
                $expectedOrd++
                $pkColumns += [PSCustomObject]@{
                    KeyOrdinal = $ord
                    ColumnId   = $pkColId
                    Name       = $pkName
                    QuotedName = $pkQuoted
                }
            }
        }
        finally { $r.Dispose() }
    }
    finally { $pkCmd.Dispose() }

    if ($pkColumns.Count -eq 0) {
        throw "ABORT (FAIL CLOSED): Primary-key metadata missing for dbo.$TableName; deterministic unique row ordering cannot be established."
    }

    # Fail closed on any unsupported SQL data type (no silent omission or weak fallback)
    $charTypes = @('nvarchar', 'varchar', 'nchar', 'char')
    $binTypes  = @('varbinary', 'binary')
    $supportedTypes = @(
        'int', 'bigint', 'smallint', 'tinyint', 'bit',
        'nvarchar', 'varchar', 'nchar', 'char',
        'varbinary', 'binary',
        'uniqueidentifier',
        'datetime2', 'date', 'datetime', 'datetimeoffset',
        'decimal', 'numeric'
    )
    foreach ($col in $columns) {
        if ($col.SqlType -notin $supportedTypes) {
            throw "ABORT (FAIL CLOSED): Unsupported SQL data type '$($col.SqlType)' on dbo.$TableName.$($col.Name). Refusing weak fallback."
        }
    }

    # Build safe SELECT projection using server-generated QUOTENAME identifiers.
    # All character columns are converted to varbinary(max) in SQL to read exact raw SQL storage bytes via GetBytes() (zero GetString() on data).
    # All character and binary columns also project exact total logical byte length upfront for chunk-independent streaming.
    $selectExprs = New-Object System.Collections.Generic.List[string]
    $nextOrdinal = 0
    foreach ($col in $columns) {
        if ($col.SqlType -in $charTypes) {
            $col.LenOrdinal = $nextOrdinal
            $col.ValOrdinal = $nextOrdinal + 1
            $nextOrdinal   += 2
            $selectExprs.Add("CAST(DATALENGTH(CONVERT(varbinary(max), $($col.QuotedName))) AS bigint)")
            $selectExprs.Add("CONVERT(varbinary(max), $($col.QuotedName))")
        }
        elseif ($col.SqlType -in $binTypes) {
            $col.LenOrdinal = $nextOrdinal
            $col.ValOrdinal = $nextOrdinal + 1
            $nextOrdinal   += 2
            $selectExprs.Add("CAST(DATALENGTH($($col.QuotedName)) AS bigint)")
            $selectExprs.Add($col.QuotedName)
        }
        else {
            $col.LenOrdinal = -1
            $col.ValOrdinal = $nextOrdinal
            $nextOrdinal   += 1
            $selectExprs.Add($col.QuotedName)
        }
    }
    $selectList  = $selectExprs -join ', '
    $orderByList = ($pkColumns | ForEach-Object { "$($_.QuotedName) ASC" }) -join ', '

    $dataHasher   = [System.Security.Cryptography.IncrementalHash]::CreateHash([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $schemaHasher = [System.Security.Cryptography.IncrementalHash]::CreateHash([System.Security.Cryptography.HashAlgorithmName]::SHA256)
    $streamBuf    = New-Object byte[] $BufferSize
    [int64]$rowCount = 0

    try {
        # Write identical canonical delimiter-free metadata into both data and schema hashers
        Write-RmsFpMetadata -Hasher $dataHasher   -SchemaName 'dbo' -TableName $TableName -Columns $columns -PkColumns $pkColumns
        Write-RmsFpMetadata -Hasher $schemaHasher -SchemaName 'dbo' -TableName $TableName -Columns $columns -PkColumns $pkColumns

        $dataCmd = $Connection.CreateCommand()
        try {
            $dataCmd.CommandText    = "SELECT $selectList FROM [dbo].$quotedTable ORDER BY $orderByList;"
            $dataCmd.CommandTimeout = 120
            $reader = $dataCmd.ExecuteReader([System.Data.CommandBehavior]::SequentialAccess)
            try {
                if ($reader.FieldCount -ne $nextOrdinal) {
                    throw "ABORT (FAIL CLOSED): Unexpected reader FieldCount $($reader.FieldCount) (expected $nextOrdinal) for dbo.$TableName."
                }
                while ($reader.Read()) {
                    $rowCount++
                    $dataHasher.AppendData([byte[]]@(0x10))
                    foreach ($col in $columns) {
                        if ($col.SqlType -in $charTypes -or $col.SqlType -in $binTypes) {
                            $lenIdx = $col.LenOrdinal
                            $valIdx = $col.ValOrdinal
                            if ($reader.IsDBNull($lenIdx)) {
                                if (-not $reader.IsDBNull($valIdx)) {
                                    throw "ABORT (FAIL CLOSED): Inconsistent NULL length with non-NULL payload on dbo.$TableName.$($col.Name) row $rowCount."
                                }
                                Write-RmsFpFrameStrictUtf8 -Hasher $dataHasher -Tag 0x20 -Text $col.SqlType
                                continue
                            }
                            $declaredLen = $reader.GetInt64($lenIdx)
                            if ($reader.IsDBNull($valIdx)) {
                                throw "ABORT (FAIL CLOSED): Inconsistent non-NULL length ($declaredLen) with NULL payload on dbo.$TableName.$($col.Name) row $rowCount."
                            }
                            $streamTag = switch ($col.SqlType) {
                                'nvarchar'  { [byte]0x41 }
                                'varchar'   { [byte]0x42 }
                                'nchar'     { [byte]0x43 }
                                'char'      { [byte]0x44 }
                                'varbinary' { [byte]0x51 }
                                'binary'    { [byte]0x52 }
                                default     { throw "ABORT (FAIL CLOSED): Unexpected streamed SQL type '$($col.SqlType)'." }
                            }
                            $readChunkSb = {
                                param([int64]$off, [byte[]]$buf, [int]$cnt)
                                return [int]$reader.GetBytes($valIdx, $off, $buf, 0, $cnt)
                            }
                            Write-RmsFpBinaryStream -Hasher $dataHasher -Tag $streamTag -DeclaredLength $declaredLen -ReadChunk $readChunkSb -Buffer $streamBuf -Context "dbo.$TableName.$($col.Name) row $rowCount"
                            continue
                        }

                        $valIdx = $col.ValOrdinal
                        if ($reader.IsDBNull($valIdx)) {
                            Write-RmsFpFrameStrictUtf8 -Hasher $dataHasher -Tag 0x20 -Text $col.SqlType
                            continue
                        }
                        switch ($col.SqlType) {
                            'int' {
                                $dataHasher.AppendData([byte[]]@(0x31))
                                Write-RmsFpBeInt32 -Hasher $dataHasher -Value $reader.GetInt32($valIdx)
                            }
                            'bigint' {
                                $dataHasher.AppendData([byte[]]@(0x32))
                                Write-RmsFpBeInt64 -Hasher $dataHasher -Value $reader.GetInt64($valIdx)
                            }
                            'smallint' {
                                $dataHasher.AppendData([byte[]]@(0x33))
                                Write-RmsFpBeInt16 -Hasher $dataHasher -Value $reader.GetInt16($valIdx)
                            }
                            'tinyint' {
                                $dataHasher.AppendData([byte[]]@(0x34, $reader.GetByte($valIdx)))
                            }
                            'bit' {
                                $bVal = if ($reader.GetBoolean($valIdx)) { [byte]1 } else { [byte]0 }
                                $dataHasher.AppendData([byte[]]@(0x35, $bVal))
                            }
                            'uniqueidentifier' {
                                Write-RmsFpFrameBytes -Hasher $dataHasher -Tag 0x61 -Bytes ($reader.GetGuid($valIdx).ToByteArray())
                            }
                            'datetime2' {
                                $dataHasher.AppendData([byte[]]@(0x71))
                                Write-RmsFpBeInt64 -Hasher $dataHasher -Value $reader.GetDateTime($valIdx).Ticks
                            }
                            'date' {
                                $dataHasher.AppendData([byte[]]@(0x72))
                                Write-RmsFpBeInt64 -Hasher $dataHasher -Value $reader.GetDateTime($valIdx).Ticks
                            }
                            'datetime' {
                                $dataHasher.AppendData([byte[]]@(0x73))
                                Write-RmsFpBeInt64 -Hasher $dataHasher -Value $reader.GetDateTime($valIdx).Ticks
                            }
                            'datetimeoffset' {
                                $dto = $reader.GetDateTimeOffset($valIdx)
                                $dataHasher.AppendData([byte[]]@(0x74))
                                Write-RmsFpBeInt64 -Hasher $dataHasher -Value $dto.UtcTicks
                                Write-RmsFpBeInt16 -Hasher $dataHasher -Value ([int16]$dto.Offset.TotalMinutes)
                            }
                            { $_ -in @('decimal', 'numeric') } {
                                $decTag = if ($_ -eq 'decimal') { [byte]0x81 } else { [byte]0x82 }
                                $sd     = $reader.GetSqlDecimal($valIdx)
                                $pos    = if ($sd.IsPositive) { [byte]1 } else { [byte]0 }
                                $dataHasher.AppendData([byte[]]@($decTag, $sd.Precision, $sd.Scale, $pos))
                                foreach ($word in $sd.Data) {
                                    Write-RmsFpBeInt32 -Hasher $dataHasher -Value $word
                                }
                            }
                            default {
                                throw "ABORT (FAIL CLOSED): Unsupported SQL data type '$($col.SqlType)' on dbo.$TableName.$($col.Name)."
                            }
                        }
                    }
                    $dataHasher.AppendData([byte[]]@(0x11))
                }
            }
            finally { $reader.Dispose() }
        }
        finally { $dataCmd.Dispose() }

        $dataHasher.AppendData([byte[]]@(0xFF))
        Write-RmsFpBeInt64 -Hasher $dataHasher -Value $rowCount

        $dataDigest   = ([BitConverter]::ToString($dataHasher.GetHashAndReset())).Replace('-', '').ToLowerInvariant()
        $schemaDigest = ([BitConverter]::ToString($schemaHasher.GetHashAndReset())).Replace('-', '').ToLowerInvariant()

        return [ordered]@{
            RowCount      = $rowCount
            Sha256        = $dataDigest
            SchemaSha256  = $schemaDigest
            ColumnCount   = $columns.Count
            FormatVersion = $script:RmsFingerprintVersion
        }
    }
    finally {
        $dataHasher.Dispose()
        $schemaHasher.Dispose()
    }
}

function Get-RmsAllTableFingerprints {
    param(
        [Parameter(Mandatory = $true)][string]$ConnectionString,
        [int]$BufferSize = 65536
    )

    $results = [ordered]@{}
    $conn = New-Object System.Data.SqlClient.SqlConnection($ConnectionString)
    try {
        $conn.Open()
        foreach ($tbl in $script:RmsExpectedTableColumns.Keys) {
            if ($results.Contains($tbl)) { throw "ABORT: Duplicate table fingerprint key '$tbl'." }
            $fp = Get-RmsTableFingerprint -Connection $conn -TableName $tbl -BufferSize $BufferSize
            if ($fp.FormatVersion -ne $script:RmsFingerprintVersion) {
                throw "ABORT: Fingerprint version mismatch for dbo.$tbl (expected '$($script:RmsFingerprintVersion)', got '$($fp.FormatVersion)')."
            }
            if ($fp.RowCount -lt 0) {
                throw "ABORT: Invalid negative row count for dbo.$tbl ($($fp.RowCount))."
            }
            if ($fp.Sha256 -notmatch '^[0-9a-f]{64}$' -or $fp.SchemaSha256 -notmatch '^[0-9a-f]{64}$') {
                throw "ABORT: Invalid SHA-256 digest format for dbo.$tbl."
            }
            $expectedColCount = $script:RmsExpectedTableColumns[$tbl]
            if ($fp.ColumnCount -ne $expectedColCount) {
                throw "ABORT: Column count mismatch for dbo.$tbl (expected $expectedColCount, got $($fp.ColumnCount))."
            }
            $results[$tbl] = $fp
        }
    }
    finally {
        if ($conn.State -ne 'Closed') { $conn.Close() }
        $conn.Dispose()
    }

    if ($results.Count -ne $script:RmsExpectedTableColumns.Count) {
        throw "ABORT: Expected $($script:RmsExpectedTableColumns.Count) table fingerprints, computed $($results.Count)."
    }
    return $results
}

function Save-VerifiedEvidenceFile {
    param(
        [Parameter(Mandatory = $true)][string]$DestinationPath,
        [Parameter(Mandatory = $true)][string]$Content,
        [switch]$ValidateAsJsonState
    )

    if ([string]::IsNullOrWhiteSpace($Content)) {
        throw "ABORT (FAIL CLOSED): Refusing to write empty evidence content to '$DestinationPath'."
    }
    $parentDir = Split-Path -Path $DestinationPath -Parent
    if (-not (Test-Path -LiteralPath $parentDir -PathType Container)) {
        throw "ABORT (FAIL CLOSED): Evidence destination directory '$parentDir' does not exist."
    }
    if (Test-Path -LiteralPath $DestinationPath) {
        throw "ABORT (FAIL CLOSED): Refusing to overwrite existing accepted evidence file '$DestinationPath'."
    }

    $tmpPath = "$DestinationPath.incomplete.tmp"
    if (Test-Path -LiteralPath $tmpPath) {
        throw "ABORT (FAIL CLOSED): Existing incomplete staging artifact '$tmpPath' detected. Inspect and resolve before proceeding."
    }

    $utf8NoBomStrict = New-Object System.Text.UTF8Encoding($false, $true)
    try {
        [System.IO.File]::WriteAllText($tmpPath, $Content, $utf8NoBomStrict)
    }
    catch {
        throw "ABORT (FAIL CLOSED): Failed writing staging evidence file '$tmpPath' ($($_.Exception.Message))."
    }

    if (-not (Test-Path -LiteralPath $tmpPath -PathType Leaf) -or (Get-Item -LiteralPath $tmpPath -ErrorAction Stop).Length -le 0) {
        throw "ABORT (FAIL CLOSED): Staging evidence file '$tmpPath' is missing or 0 bytes."
    }

    $readBackTmp = [System.IO.File]::ReadAllText($tmpPath, $utf8NoBomStrict)
    if ($readBackTmp -ne $Content) {
        throw "ABORT (FAIL CLOSED): Readback mismatch on staging evidence file '$tmpPath'; artifact left marked .incomplete.tmp and rejected."
    }

    if ($ValidateAsJsonState) {
        try {
            $parsed = $readBackTmp | ConvertFrom-Json -ErrorAction Stop
        }
        catch {
            throw "ABORT (FAIL CLOSED): JSON readback deserialization failed for '$tmpPath' ($($_.Exception.Message))."
        }
        if ($parsed.FingerprintVersion -ne $script:RmsFingerprintVersion) {
            throw "ABORT (FAIL CLOSED): JSON readback FingerprintVersion mismatch in '$tmpPath' (expected '$($script:RmsFingerprintVersion)', got '$($parsed.FingerprintVersion)')."
        }
        if ($null -eq $parsed.Meta -or $null -eq $parsed.Metrics -or $null -eq $parsed.Tables -or $null -eq $parsed.Sequences -or $null -eq $parsed.Ident) {
            throw "ABORT (FAIL CLOSED): JSON readback missing required top-level state section(s) in '$tmpPath'."
        }
        if ([string]::IsNullOrWhiteSpace([string]$parsed.Meta.CapturedUtc) -or
            [string]$parsed.Meta.DatabaseState -ne 'ONLINE' -or
            [string]$parsed.Meta.UserAccess -ne 'MULTI_USER' -or
            [string]$parsed.Meta.EFHistory -ne 'NULL') {
            throw "ABORT (FAIL CLOSED): JSON readback failed Stage C Meta invariant validation in '$tmpPath'."
        }
        $expectedMetricInvariants = [ordered]@{
            UserTables                = 9
            DisabledOrUntrustedChecks = 0
            DisabledTriggers          = 0
            TotalChecks               = 13
            TotalTriggers             = 5
            ConvergedEmpIndexes       = 0
        }
        $parsedMetricProps = @($parsed.Metrics.PSObject.Properties)
        if ($parsedMetricProps.Count -ne $expectedMetricInvariants.Count) {
            throw "ABORT (FAIL CLOSED): JSON readback Metrics key count mismatch in '$tmpPath' (expected $($expectedMetricInvariants.Count), got $($parsedMetricProps.Count))."
        }
        foreach ($mp in $parsedMetricProps) {
            if (-not $expectedMetricInvariants.Contains($mp.Name) -or
                $null -eq $mp.Value -or -not ($mp.Value -is [int] -or $mp.Value -is [long]) -or
                [int]$mp.Value -ne $expectedMetricInvariants[$mp.Name]) {
                throw "ABORT (FAIL CLOSED): JSON readback failed Stage C Metric invariant validation for '$($mp.Name)' in '$tmpPath'."
            }
        }
        $parsedTableProps = @($parsed.Tables.PSObject.Properties)
        if ($parsedTableProps.Count -ne $script:RmsExpectedTableColumns.Count) {
            throw "ABORT (FAIL CLOSED): JSON readback table count mismatch in '$tmpPath' (expected $($script:RmsExpectedTableColumns.Count), got $($parsedTableProps.Count))."
        }
        foreach ($tbl in $script:RmsExpectedTableColumns.Keys) {
            $tObj = $parsed.Tables.$tbl
            $expCols = $script:RmsExpectedTableColumns[$tbl]
            if ($null -eq $tObj -or
                $null -eq $tObj.RowCount -or [int64]$tObj.RowCount -lt 0 -or
                $null -eq $tObj.ColumnCount -or [int]$tObj.ColumnCount -ne $expCols -or
                ([string]$tObj.Sha256) -notmatch '^[0-9a-f]{64}$' -or
                ([string]$tObj.SchemaSha256) -notmatch '^[0-9a-f]{64}$' -or
                ([string]$tObj.FormatVersion) -ne $script:RmsFingerprintVersion) {
                throw "ABORT (FAIL CLOSED): JSON readback failed RMS-FP-v2 table fingerprint validation (RowCount/ColumnCount/Sha256/SchemaSha256/FormatVersion) for '$tbl' in '$tmpPath'."
            }
        }
        if ($null -eq $parsed.Sequences.RMS_EmployeeIdSequence -or $null -eq $parsed.Sequences.RMS_TransactionIdSequence -or $null -eq $parsed.Ident.Statuses) {
            throw "ABORT (FAIL CLOSED): JSON readback missing required sequence or Statuses identity values in '$tmpPath'."
        }
    }

    Move-Item -LiteralPath $tmpPath -Destination $DestinationPath -ErrorAction Stop

    if (-not (Test-Path -LiteralPath $DestinationPath -PathType Leaf) -or (Get-Item -LiteralPath $DestinationPath -ErrorAction Stop).Length -le 0) {
        throw "ABORT (FAIL CLOSED): Finalized evidence file '$DestinationPath' is missing or 0 bytes after rename."
    }
    $readBackFinal = [System.IO.File]::ReadAllText($DestinationPath, $utf8NoBomStrict)
    if ($readBackFinal -ne $Content) {
        throw "ABORT (FAIL CLOSED): Post-rename readback verification failed for '$DestinationPath'."
    }
}

$runTs        = Get-Date -Format 'yyyyMMdd_HHmmss'
$preLog       = Join-Path $outputsDir "RMS_pre_adoption_state_$runTs.txt"
$preStatePath = Join-Path $outputsDir "RMS_pre_adoption_state_$runTs.json"

$preQuery = @"
SET NOCOUNT ON;
SELECT N'META|CapturedUtc|' + CONVERT(nvarchar(30), SYSUTCDATETIME(), 126)
UNION ALL SELECT N'META|DatabaseState|' + (state_desc COLLATE DATABASE_DEFAULT) FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|UserAccess|' + (user_access_desc COLLATE DATABASE_DEFAULT) FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|EFHistory|' + ISNULL(CAST(OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') AS nvarchar(30)), N'NULL')
UNION ALL SELECT N'METRIC|UserTables|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT N'METRIC|DisabledOrUntrustedChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT N'METRIC|DisabledTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT N'METRIC|TotalChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints
UNION ALL SELECT N'METRIC|TotalTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT N'METRIC|ConvergedEmpIndexes|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId')
UNION ALL SELECT N'SEQ|' + (name COLLATE DATABASE_DEFAULT) + N'|' + CAST(CAST(current_value AS bigint) AS nvarchar(30)) FROM sys.sequences WHERE is_ms_shipped = 0
UNION ALL SELECT N'IDENT|Statuses|' + ISNULL(CAST(CAST(IDENT_CURRENT(N'dbo.Statuses') AS bigint) AS nvarchar(30)), N'NULL');
"@

$preOut = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q $preQuery 2>&1
$sqlExit = $LASTEXITCODE
if ($sqlExit -ne 0) {
    $preOut | ForEach-Object { Write-Host $_ }
    throw "ABORT: Stage C pre-adoption snapshot sqlcmd failed (exit code $sqlExit). Baseline evidence was NOT written."
}

$preLines = @($preOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($preLines.Count -eq 0) {
    throw "ABORT: Stage C pre-adoption snapshot returned empty output. Baseline evidence was NOT written."
}

$preState = [ordered]@{
    FingerprintVersion = $script:RmsFingerprintVersion
    Meta               = [ordered]@{}
    Metrics            = [ordered]@{}
    Tables             = [ordered]@{}
    Sequences          = [ordered]@{}
    Ident              = [ordered]@{}
}

foreach ($line in $preLines) {
    $p = $line -split '\|'
    switch ($p[0]) {
        'META' {
            if ($p.Count -ne 3 -or [string]::IsNullOrWhiteSpace($p[1]) -or [string]::IsNullOrWhiteSpace($p[2])) {
                throw "ABORT: Stage C malformed META record '$line'."
            }
            if ($preState.Meta.Contains($p[1])) { throw "ABORT: Stage C duplicate META key '$($p[1])'." }
            $preState.Meta[$p[1]] = $p[2]
        }
        'METRIC' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT: Stage C malformed METRIC record '$line'."
            }
            if ($preState.Metrics.Contains($p[1])) { throw "ABORT: Stage C duplicate METRIC key '$($p[1])'." }
            $preState.Metrics[$p[1]] = [int]$p[2]
        }
        'SEQ' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT: Stage C malformed SEQ record '$line'."
            }
            if ($preState.Sequences.Contains($p[1])) { throw "ABORT: Stage C duplicate SEQ key '$($p[1])'." }
            $preState.Sequences[$p[1]] = [long]$p[2]
        }
        'IDENT' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT: Stage C malformed IDENT record '$line'."
            }
            if ($preState.Ident.Contains($p[1])) { throw "ABORT: Stage C duplicate IDENT key '$($p[1])'." }
            $preState.Ident[$p[1]] = [long]$p[2]
        }
        default {
            throw "ABORT: Stage C unexpected SQL output line '$line'."
        }
    }
}

# Compute streaming RMS-FP-v2 lossless SHA-256 fingerprints across all 9 tables (read-only connection)
$fpConnString = "Server=(localdb)\MSSQLLocalDB;Database=RMS;Integrated Security=True;ApplicationIntent=ReadOnly;Pooling=false;"
$preState.Tables = Get-RmsAllTableFingerprints -ConnectionString $fpConnString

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
    if (-not $preState.Metrics.Contains($k)) {
        $preFailures += "Missing METRIC.$k"
    }
    elseif ($preState.Metrics[$k] -ne $expectedPreMetrics[$k]) {
        $preFailures += "METRIC.$k expected $($expectedPreMetrics[$k]), got $($preState.Metrics[$k])"
    }
}

foreach ($tbl in $script:RmsExpectedTableColumns.Keys) {
    if (-not $preState.Tables.Contains($tbl)) {
        $preFailures += "Missing TABLE.$tbl fingerprint record"
    }
}
if ($preState.Tables.Count -ne $script:RmsExpectedTableColumns.Count) {
    $preFailures += "Expected $($script:RmsExpectedTableColumns.Count) table fingerprints, got $($preState.Tables.Count)"
}

$expectedSequences = @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')
foreach ($seq in $expectedSequences) {
    if (-not $preState.Sequences.Contains($seq)) {
        $preFailures += "Missing SEQ.$seq"
    }
}
if ($preState.Sequences.Count -ne $expectedSequences.Count) {
    $preFailures += "Expected $($expectedSequences.Count) sequence records, got $($preState.Sequences.Count)"
}

if (-not $preState.Ident.Contains('Statuses')) {
    $preFailures += "Missing IDENT.Statuses"
}

if ($preFailures.Count -gt 0) {
    Write-Host "Stage C assertion failures:" -ForegroundColor Red
    $preFailures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    throw "ABORT: Stage C pre-adoption state validation failed ($($preFailures.Count) failure(s)). Baseline evidence was NOT written."
}

$preTableLines = foreach ($tbl in $script:RmsExpectedTableColumns.Keys) {
    $t = $preState.Tables[$tbl]
    "TABLE|$tbl|$($t.RowCount)|$($t.FormatVersion)|$($t.ColumnCount)|$($t.Sha256)|$($t.SchemaSha256)"
}
$preText = (@("FP_VERSION|$($script:RmsFingerprintVersion)") + $preLines + $preTableLines) -join [Environment]::NewLine
$preJson = $preState | ConvertTo-Json -Depth 6

# Persist both evidence files via temp staging + strict readback + JSON deserialization verification
Save-VerifiedEvidenceFile -DestinationPath $preLog       -Content $preText
Save-VerifiedEvidenceFile -DestinationPath $preStatePath -Content $preJson -ValidateAsJsonState

Write-Host $preText
Write-Host "Stage C PASS: All pre-adoption assertions and RMS-FP-v2 lossless SHA-256 fingerprints succeeded; evidence files written and readback-verified ($preLog, $preStatePath)." -ForegroundColor Green
```

- **Expected output:** `sqlcmd` exits `0`, every structured assertion passes (`ONLINE`, `MULTI_USER`, `EFHistory = NULL`, `UserTables = 9`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 0`), all 9 tables produce valid 64-hex `RMS-FP-v2` SHA-256 data and schema fingerprints covering all 57 columns, both sequences (`RMS_EmployeeIdSequence`, `RMS_TransactionIdSequence`) and `Statuses` identity are captured, and both `$preLog` and `$preStatePath` pass atomic staging + strict UTF-8 readback + full JSON validation (including `SchemaSha256` and `ColumnCount`).
- **Abort condition:** Non-zero `sqlcmd` exit code, unsupported SQL column type, missing/duplicate/non-consecutive primary-key metadata, non-lossless metadata identifier, premature/truncated binary stream read, empty/malformed record, wrong working directory or missing `outputs/`, any failed assertion, or any file-write/readback/JSON validation failure. **Accepted baseline files are not finalized; abort and investigate before Stage D.**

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
- **LocalDB Security Context, UAC Mapped Drives, and UNC Access Limitation:**
  - `(localdb)\MSSQLLocalDB` runs under the **interactive Windows user's security context** (not `NT SERVICE\MSSQLSERVER`).
  - Mapped network drive letters (e.g., `Z:\`) may **not** be visible consistently across elevated Administrator and non-elevated UAC tokens; use direct physical drive paths or full UNC paths (`\\server\share\...`), never assuming a mapped drive letter works across token elevation boundaries.
  - UNC share accessibility depends on the exact SMB credentials and share/NTFS permissions available to the actual LocalDB process.
  - **A successful `Copy-Item` by the operator (or visibility in File Explorer) does NOT prove that SQL Server / LocalDB can read or verify the same UNC path.** Stage D (`BACKUP DATABASE`) and Stage E (`RESTORE VERIFYONLY WITH CHECKSUM` on **both** `$primaryBak` and `$secondaryBak`) must prove actual SQL Server / LocalDB access—otherwise abort immediately.
- **Persisted Stage D Backup Manifest (`RMS_backup_manifest_<bakTs>.json`):** Stage D writes a readback-verified JSON manifest (via `Save-VerifiedEvidenceFile`) recording the change-window `$runTs`, backup timestamp, exact full paths, byte lengths, SHA-256 hashes of both copies, backup options (`COPY_ONLY`, `CHECKSUM`), and `$storageAttestation`. Section 2 Recovery Step 2 programmatically enforces this manifest so no stale, arbitrary, or historical Phase 3 backup can ever be restored accidentally.

```powershell
if ([string]::IsNullOrWhiteSpace($runTs)) {
    throw "ABORT (FAIL CLOSED): Stage C `$runTs is not set in this PowerShell session. Run Stage C before Stage D."
}
if ($null -eq (Get-Command -Name 'Save-VerifiedEvidenceFile' -CommandType Function -ErrorAction SilentlyContinue)) {
    throw "ABORT (FAIL CLOSED): Stage C Save-VerifiedEvidenceFile helper is not loaded in this session. Run Stage C before Stage D."
}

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

$hPrimary   = (Get-FileHash -LiteralPath $primaryBak -Algorithm SHA256).Hash.ToUpperInvariant()
$hSecondary = (Get-FileHash -LiteralPath $secondaryBak -Algorithm SHA256).Hash.ToUpperInvariant()
Get-Item -LiteralPath $primaryBak, $secondaryBak | Select-Object FullName, Length, CreationTime
Write-Output "Primary SHA256:   $hPrimary"
Write-Output "Secondary SHA256: $hSecondary"
Write-Output "Storage Record:   $storageAttestation"
if ($hPrimary -ne $hSecondary) {
    throw "ABORT: SHA-256 mismatch between primary and off-project backup copies!"
}

# Persist readback-verified Stage D backup manifest for fail-closed Recovery Step 2 identity/hash enforcement
$backupManifestPath = Join-Path $outputsDir "RMS_backup_manifest_$bakTs.json"
$backupManifest = [ordered]@{
    ManifestVersion    = 'RMS-BAK-v1'
    ChangeWindowRunId  = $runTs
    BackupTimestamp    = $bakTs
    CreatedUtc         = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    ServerInstance     = '(localdb)\MSSQLLocalDB'
    DatabaseName       = 'RMS'
    BackupOptions      = @('COPY_ONLY', 'CHECKSUM')
    PrimaryBackup      = [ordered]@{
        FullPath    = [System.IO.Path]::GetFullPath($primaryBak)
        FileName    = [System.IO.Path]::GetFileName($primaryBak)
        LengthBytes = [int64]$primaryLen
        Sha256      = $hPrimary
    }
    SecondaryBackup    = [ordered]@{
        FullPath    = [System.IO.Path]::GetFullPath($secondaryBak)
        FileName    = [System.IO.Path]::GetFileName($secondaryBak)
        LengthBytes = [int64]$secondaryLen
        Sha256      = $hSecondary
    }
    StorageAttestation = $storageAttestation
}
$manifestJson = $backupManifest | ConvertTo-Json -Depth 6
Save-VerifiedEvidenceFile -DestinationPath $backupManifestPath -Content $manifestJson

$manifestUtf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
$manifestVerify     = [System.IO.File]::ReadAllText($backupManifestPath, $manifestUtf8Strict) | ConvertFrom-Json -ErrorAction Stop
if ($manifestVerify.ManifestVersion -ne 'RMS-BAK-v1' -or
    $manifestVerify.ChangeWindowRunId -ne $runTs -or
    $manifestVerify.PrimaryBackup.Sha256 -ne $hPrimary -or
    $manifestVerify.SecondaryBackup.Sha256 -ne $hSecondary -or
    [string]::IsNullOrWhiteSpace([string]$manifestVerify.StorageAttestation)) {
    throw "ABORT (FAIL CLOSED): Stage D backup manifest '$backupManifestPath' failed semantic readback verification."
}
Write-Host "Stage D PASS: Fresh COPY_ONLY/CHECKSUM backup pair verified by SHA-256 and manifest persisted ($backupManifestPath)." -ForegroundColor Green
```

- **Expected output:**
  - `sys.master_files` query exits `0` and lists every RMS data (`ROWS`) and transaction-log (`LOG`) file with its mapped volume and Windows-visible `DiskNumber`.
  - For local external drives: `Windows-visible disk separation check passed; underlying physical storage independence requires operator verification.` plus recorded operator attestation.
  - For UNC shares: `UNC OPERATOR ATTESTATION RECORDED — AUTOMATED PHYSICAL INDEPENDENCE NOT PROVEN.` plus recorded operator attestation.
  - `BACKUP DATABASE successfully processed ...` with `sqlcmd` exit code `0`.
  - Both `$primaryBak` and `$secondaryBak` exist with equal non-zero `Length` and identical `SHA256` hashes, `$secondaryBak` resides strictly outside `C:\Users\basil\Downloads\RMS\RMS`, and `$backupManifestPath` passes strict UTF-8 atomic write + semantic readback verification.
- **Abort condition:** Missing Stage C `$runTs` or `Save-VerifiedEvidenceFile`, wrong working directory or missing `outputs/`, unconfigured placeholder path or missing operator attestation, unreachable external directory, `$secondaryBak` at or inside the repository root, any NTFS mount point/junction/reparse point along repository/DB-file/backup paths, `sys.master_files` query failure or missing data/log files, any unavailable RMS database file path, any unmappable local volume or `Get-Partition` / `DiskNumber` failure, local/loopback/DNS-aliased UNC host, UNC host matching an active RMS database file host, unconfirmed UNC share, **any shared Windows-visible disk with the repository or any RMS data/log file** (unconditional abort — no override), non-zero `sqlcmd` exit code, missing or zero-byte file, length mismatch, copy error, SHA-256 mismatch, or backup manifest persistence/readback failure. **Abort immediately; do not proceed to Stage E or Stage F.**

### Stage E — Verify Both Fresh Backups with `RESTORE VERIFYONLY WITH CHECKSUM`

Verify the integrity of **both** the primary fresh backup and the independent off-project copy before executing any database modification (also proving that the actual SQL Server / LocalDB process can read both paths, including any UNC share):

```powershell
if ([string]::IsNullOrWhiteSpace($primaryBak) -or [string]::IsNullOrWhiteSpace($secondaryBak)) {
    throw "ABORT: `$primaryBak and `$secondaryBak must be set from Stage D in this same PowerShell session before running Stage E."
}
if ([string]::IsNullOrWhiteSpace($storageAttestation) -or [string]::IsNullOrWhiteSpace($backupManifestPath) -or -not (Test-Path -LiteralPath $backupManifestPath -PathType Leaf)) {
    throw "ABORT: Stage D `$storageAttestation or persisted backup manifest `$backupManifestPath is missing; confirm Stage D completed cleanly before running Stage E."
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

*(Proceed ONLY after Stages A, B, C, D, and E have all passed without error. `RMS-BACKEND/Program.cs` builds configuration via `WebApplication.CreateBuilder(args)` with no custom configuration providers, and `RmsMigrationRunner.RunAsync` validates `IHostEnvironment.IsDevelopment()` and `IConfiguration.GetConnectionString("DefaultConnection")` via `RmsMigrationRunner.ValidateLocalDevelopmentTarget`. Stages F, H, and I intentionally pass `--no-launch-profile` to `dotnet run` so `RMS-BACKEND/Properties/launchSettings.json` environment variables are NOT injected, and `Assert-RmsMigrationWorkingDirAndTarget` validates the exact .NET Development configuration precedence before every migration CLI invocation:)*

1. **Environment check (fail closed on conflicts):** Requires `ASPNETCORE_ENVIRONMENT=Development` and rejects any conflicting non-empty `ASPNETCORE_ENVIRONMENT` or `DOTNET_ENVIRONMENT` (never silently overwrites a conflicting override).
2. **`RMS-BACKEND/appsettings.json`** (required base file).
3. **`RMS-BACKEND/appsettings.Development.json`** (optional Development override; if present, must be valid UTF-8 JSON and overrides `ConnectionStrings:DefaultConnection` when defined).
4. **User Secrets** (active in Development **only** when `<UserSecretsId>` is configured in `RMS-BACKEND/RMS-BACKEND.csproj` or an ancestor `Directory.Build.props`/`Directory.Build.targets`; currently `RMS-BACKEND.csproj` defines no `<UserSecretsId>`, so User Secrets are inactive unless configured—if configured, `secrets.json` is resolved and inspected, failing closed if the secrets root or JSON cannot be safely resolved).
5. **Environment variables** (`ConnectionStrings__DefaultConnection`, `ConnectionStrings:DefaultConnection`, and .NET `EnvironmentVariablesConfigurationProvider` prefix aliases `SQLCONNSTR_DefaultConnection`, `SQLAZURECONNSTR_DefaultConnection`, `MYSQLCONNSTR_DefaultConnection`, `POSTGRESQLCONNSTR_DefaultConnection`, `CUSTOMCONNSTR_DefaultConnection`; fails closed on multiple conflicting connection env vars or unexpected `ASPNETCORE_`/`DOTNET_` connection-string prefixes).
6. **Launch profile (`RMS-BACKEND/Properties/launchSettings.json`):** Explicitly bypassed by `--no-launch-profile` in Stages F, H, and I (when `-UseLaunchProfile` is explicitly enabled, the guard also resolves the active `commandName: "Project"` profile and validates its `environmentVariables`).

Raw connection strings, passwords, and secrets are **never printed**.

```powershell
function Assert-RmsMigrationWorkingDirAndTarget {
    param(
        [Parameter(Mandatory = $true)][string]$StageLabel,
        [string]$ExpectedRepoRoot = "C:\Users\basil\Downloads\RMS\RMS",
        [string]$UserSecretsBaseDir = $(if ($env:APPDATA) { Join-Path $env:APPDATA 'Microsoft\UserSecrets' } else { '' }),
        [switch]$UseLaunchProfile,
        [string]$LaunchProfileName = ''
    )

    $normRepoRoot = [System.IO.Path]::GetFullPath($ExpectedRepoRoot).TrimEnd('\')
    $currentDir   = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
    if (-not $currentDir.Equals($normRepoRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
        -not (Test-Path -LiteralPath (Join-Path $currentDir '.git'))) {
        throw "ABORT (FAIL CLOSED): $StageLabel must run from the RMS Git repository root '$normRepoRoot' (current directory: '$currentDir')."
    }
    $backendDir  = Join-Path $normRepoRoot 'RMS-BACKEND'
    $backendProj = Join-Path $backendDir 'RMS-BACKEND.csproj'
    if (-not (Test-Path -LiteralPath $backendProj -PathType Leaf)) {
        throw "ABORT (FAIL CLOSED): Expected backend project file not found at '$backendProj'."
    }

    $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)

    # Collect current process environment variables into a case-insensitive map (never print raw values)
    $effectiveEnv = New-Object 'System.Collections.Generic.Dictionary[string,string]' ([System.StringComparer]::OrdinalIgnoreCase)
    $rawEnv = [System.Environment]::GetEnvironmentVariables()
    foreach ($ek in $rawEnv.Keys) {
        $effectiveEnv[[string]$ek] = [string]$rawEnv[$ek]
    }

    # Optional launchSettings.json overlay ONLY when -UseLaunchProfile is specified (Stages F/H/I pass --no-launch-profile)
    $launchProfileSummary = 'disabled (--no-launch-profile)'
    if ($UseLaunchProfile) {
        $launchPath = Join-Path $backendDir 'Properties\launchSettings.json'
        if (-not (Test-Path -LiteralPath $launchPath -PathType Leaf)) {
            throw "ABORT (FAIL CLOSED): $StageLabel requested launch profile validation, but '$launchPath' does not exist."
        }
        try {
            $launchJson = ([System.IO.File]::ReadAllText($launchPath, $utf8Strict)) | ConvertFrom-Json -ErrorAction Stop
        }
        catch {
            throw "ABORT (FAIL CLOSED): Failed reading or parsing '$launchPath' (malformed JSON or unreadable file; raw contents redacted)."
        }
        if ($null -eq $launchJson.profiles) {
            throw "ABORT (FAIL CLOSED): '$launchPath' has no 'profiles' section."
        }
        $selectedProfileName = $null
        $selectedProfileObj  = $null
        if (-not [string]::IsNullOrWhiteSpace($LaunchProfileName)) {
            $pMatch = $launchJson.profiles.PSObject.Properties | Where-Object { $_.Name -ieq $LaunchProfileName } | Select-Object -First 1
            if ($null -eq $pMatch) {
                throw "ABORT (FAIL CLOSED): Launch profile '$LaunchProfileName' not found in '$launchPath'."
            }
            $selectedProfileName = $pMatch.Name
            $selectedProfileObj  = $pMatch.Value
        }
        else {
            $pMatch = $launchJson.profiles.PSObject.Properties | Where-Object { $null -ne $_.Value -and [string]$_.Value.commandName -ieq 'Project' } | Select-Object -First 1
            if ($null -eq $pMatch) {
                throw "ABORT (FAIL CLOSED): No Project launch profile found in '$launchPath'."
            }
            $selectedProfileName = $pMatch.Name
            $selectedProfileObj  = $pMatch.Value
        }
        $launchProfileSummary = "profile '$selectedProfileName' (Properties/launchSettings.json)"
        if ($null -ne $selectedProfileObj.environmentVariables) {
            foreach ($evProp in @($selectedProfileObj.environmentVariables.PSObject.Properties)) {
                if ($null -eq $evProp.Value) {
                    throw "ABORT (FAIL CLOSED): Launch profile '$selectedProfileName' has null environment variable '$($evProp.Name)'."
                }
                # dotnet run applies launchSettings.json environmentVariables to the child process
                $effectiveEnv[$evProp.Name] = [string]$evProp.Value
            }
        }
    }

    # 1. Validate required Development environment (inspect BOTH ASPNETCORE_ENVIRONMENT and DOTNET_ENVIRONMENT; fail closed on conflict)
    $aspEnv    = if ($effectiveEnv.ContainsKey('ASPNETCORE_ENVIRONMENT')) { $effectiveEnv['ASPNETCORE_ENVIRONMENT'] } else { '' }
    $dotnetEnv = if ($effectiveEnv.ContainsKey('DOTNET_ENVIRONMENT')) { $effectiveEnv['DOTNET_ENVIRONMENT'] } else { '' }
    if ([string]::IsNullOrWhiteSpace($aspEnv) -or -not $aspEnv.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "ABORT (FAIL CLOSED): $StageLabel requires ASPNETCORE_ENVIRONMENT='Development' (observed '$aspEnv'). Do not continue without explicit Development configuration."
    }
    if (-not [string]::IsNullOrWhiteSpace($dotnetEnv) -and -not $dotnetEnv.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "ABORT (FAIL CLOSED): $StageLabel detected conflicting DOTNET_ENVIRONMENT='$dotnetEnv' alongside ASPNETCORE_ENVIRONMENT='$aspEnv'. Resolve conflicting environment variables explicitly; do not continue."
    }

    # Helper to extract ConnectionStrings:DefaultConnection (nested or flat) from a JSON object without printing values
    function Get-JsonDefaultConnectionOverride {
        param([object]$JsonObj, [string]$SourceLabel)
        $hasNested = $false
        $nestedVal = $null
        $csProp = $JsonObj.PSObject.Properties | Where-Object { $_.Name -ieq 'ConnectionStrings' } | Select-Object -First 1
        if ($null -ne $csProp) {
            if ($null -eq $csProp.Value) {
                throw "ABORT (FAIL CLOSED): $SourceLabel defines null ConnectionStrings section."
            }
            $dcProp = $csProp.Value.PSObject.Properties | Where-Object { $_.Name -ieq 'DefaultConnection' } | Select-Object -First 1
            if ($null -ne $dcProp) {
                $hasNested = $true
                if ($null -eq $dcProp.Value -or -not ($dcProp.Value -is [string])) {
                    throw "ABORT (FAIL CLOSED): $SourceLabel defines non-string or null ConnectionStrings:DefaultConnection."
                }
                $nestedVal = [string]$dcProp.Value
            }
        }
        $hasFlat = $false
        $flatVal = $null
        $flatProp = $JsonObj.PSObject.Properties | Where-Object { $_.Name -ieq 'ConnectionStrings:DefaultConnection' } | Select-Object -First 1
        if ($null -ne $flatProp) {
            $hasFlat = $true
            if ($null -eq $flatProp.Value -or -not ($flatProp.Value -is [string])) {
                throw "ABORT (FAIL CLOSED): $SourceLabel defines non-string or null flat ConnectionStrings:DefaultConnection."
            }
            $flatVal = [string]$flatProp.Value
        }
        if ($hasNested -and $hasFlat -and $nestedVal -ne $flatVal) {
            throw "ABORT (FAIL CLOSED): $SourceLabel defines conflicting nested and flat ConnectionStrings:DefaultConnection entries."
        }
        if ($hasFlat)   { return [PSCustomObject]@{ Found = $true; Value = $flatVal } }
        if ($hasNested) { return [PSCustomObject]@{ Found = $true; Value = $nestedVal } }
        return [PSCustomObject]@{ Found = $false; Value = $null }
    }

    $connSource  = $null
    $effectiveCs = $null

    # 2. Layer 1 (lowest precedence): RMS-BACKEND/appsettings.json (REQUIRED)
    $appSettingsPath = Join-Path $backendDir 'appsettings.json'
    if (-not (Test-Path -LiteralPath $appSettingsPath -PathType Leaf)) {
        throw "ABORT (FAIL CLOSED): Required base configuration file '$appSettingsPath' is missing."
    }
    try {
        $baseCfg = ([System.IO.File]::ReadAllText($appSettingsPath, $utf8Strict)) | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "ABORT (FAIL CLOSED): Failed reading or parsing '$appSettingsPath' (malformed JSON or unreadable file; raw contents redacted)."
    }
    $baseRes = Get-JsonDefaultConnectionOverride -JsonObj $baseCfg -SourceLabel 'RMS-BACKEND/appsettings.json'
    if ($baseRes.Found) {
        $connSource  = 'RMS-BACKEND/appsettings.json'
        $effectiveCs = $baseRes.Value
    }

    # 3. Layer 2: RMS-BACKEND/appsettings.Development.json (optional file; overrides appsettings.json when present)
    $devSettingsPath = Join-Path $backendDir 'appsettings.Development.json'
    if (Test-Path -LiteralPath $devSettingsPath -PathType Leaf) {
        try {
            $devCfg = ([System.IO.File]::ReadAllText($devSettingsPath, $utf8Strict)) | ConvertFrom-Json -ErrorAction Stop
        }
        catch {
            throw "ABORT (FAIL CLOSED): Failed reading or parsing '$devSettingsPath' (malformed JSON or unreadable file; raw contents redacted)."
        }
        $devRes = Get-JsonDefaultConnectionOverride -JsonObj $devCfg -SourceLabel 'RMS-BACKEND/appsettings.Development.json'
        if ($devRes.Found) {
            $connSource  = 'RMS-BACKEND/appsettings.Development.json'
            $effectiveCs = $devRes.Value
        }
    }

    # 4. Layer 3: User Secrets (active in Development ONLY when <UserSecretsId> is configured in csproj or Directory.Build.*)
    $userSecretsIds = @()
    $msbuildFiles = @($backendProj)
    $walkDir = $backendDir
    while (-not [string]::IsNullOrWhiteSpace($walkDir)) {
        foreach ($bp in @('Directory.Build.props', 'Directory.Build.targets')) {
            $cand = Join-Path $walkDir $bp
            if (Test-Path -LiteralPath $cand -PathType Leaf) { $msbuildFiles += $cand }
        }
        if ($walkDir.TrimEnd('\').Equals($normRepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) { break }
        $parent = Split-Path -Path $walkDir -Parent
        if ([string]::IsNullOrWhiteSpace($parent) -or $parent -eq $walkDir) { break }
        $walkDir = $parent
    }
    foreach ($mf in $msbuildFiles) {
        try {
            [xml]$xDoc = [System.IO.File]::ReadAllText($mf, $utf8Strict)
        }
        catch {
            throw "ABORT (FAIL CLOSED): Failed parsing MSBuild project/props file '$mf' ($($_.Exception.Message))."
        }
        $nodes = @($xDoc.SelectNodes('//*[local-name()="UserSecretsId"]'))
        foreach ($nd in $nodes) {
            $uid = $nd.InnerText.Trim()
            if (-not [string]::IsNullOrWhiteSpace($uid)) {
                if ($uid -match '\$\(') {
                    throw "ABORT (FAIL CLOSED): Unresolved MSBuild property expression in <UserSecretsId> inside '$mf'. Cannot safely verify User Secrets."
                }
                $userSecretsIds += $uid
            }
        }
    }
    $uniqueSecretIds = @($userSecretsIds | Select-Object -Unique)
    if ($uniqueSecretIds.Count -gt 1) {
        throw "ABORT (FAIL CLOSED): Multiple conflicting <UserSecretsId> values detected across MSBuild files."
    }
    if ($uniqueSecretIds.Count -eq 1) {
        $usId = $uniqueSecretIds[0]
        if ([string]::IsNullOrWhiteSpace($UserSecretsBaseDir)) {
            throw "ABORT (FAIL CLOSED): <UserSecretsId> is configured in RMS-BACKEND, but User Secrets base directory (APPDATA) cannot be resolved."
        }
        $secretsPath = Join-Path (Join-Path $UserSecretsBaseDir $usId) 'secrets.json'
        if (Test-Path -LiteralPath $secretsPath -PathType Leaf) {
            try {
                $secCfg = ([System.IO.File]::ReadAllText($secretsPath, $utf8Strict)) | ConvertFrom-Json -ErrorAction Stop
            }
            catch {
                throw "ABORT (FAIL CLOSED): Failed reading or parsing configured User Secrets file (malformed JSON or unreadable file; raw contents redacted)."
            }
            $secRes = Get-JsonDefaultConnectionOverride -JsonObj $secCfg -SourceLabel 'Development User Secrets (secrets.json)'
            if ($secRes.Found) {
                $connSource  = 'Development User Secrets (secrets.json)'
                $effectiveCs = $secRes.Value
            }
        }
    }

    # 5. Layer 4 (highest precedence in Development CLI without command-line ConnectionStrings args): Environment Variables
    $envConnKeys = @(
        'ConnectionStrings__DefaultConnection',
        'ConnectionStrings:DefaultConnection',
        'SQLCONNSTR_DefaultConnection',
        'SQLAZURECONNSTR_DefaultConnection',
        'MYSQLCONNSTR_DefaultConnection',
        'POSTGRESQLCONNSTR_DefaultConnection',
        'CUSTOMCONNSTR_DefaultConnection'
    )
    $prefixedEnvConnKeys = @(
        'ASPNETCORE_ConnectionStrings__DefaultConnection',
        'DOTNET_ConnectionStrings__DefaultConnection',
        'ASPNETCORE_ConnectionStrings:DefaultConnection',
        'DOTNET_ConnectionStrings:DefaultConnection'
    )
    foreach ($pk in $prefixedEnvConnKeys) {
        if ($effectiveEnv.ContainsKey($pk) -and -not [string]::IsNullOrWhiteSpace($effectiveEnv[$pk])) {
            throw "ABORT (FAIL CLOSED): Unexpected prefixed connection-string environment variable '$pk' is set. Resolve explicitly before proceeding."
        }
    }
    $matchedEnvKeys = @()
    foreach ($ek in $envConnKeys) {
        if ($effectiveEnv.ContainsKey($ek)) {
            $matchedEnvKeys += $ek
        }
    }
    if ($matchedEnvKeys.Count -gt 1) {
        throw "ABORT (FAIL CLOSED): Multiple connection-string environment overrides detected ($($matchedEnvKeys -join ', ')). Resolve conflicting environment overrides explicitly; do not continue."
    }
    if ($matchedEnvKeys.Count -eq 1) {
        $chosenKey   = $matchedEnvKeys[0]
        $connSource  = "Environment ($chosenKey)"
        $effectiveCs = $effectiveEnv[$chosenKey]
    }

    # 6. Validate final effective connection string (never print raw connection string or secrets)
    if ([string]::IsNullOrWhiteSpace($effectiveCs)) {
        throw "ABORT (FAIL CLOSED): Effective DefaultConnection from '$connSource' is missing or empty."
    }
    try {
        $csb = New-Object System.Data.SqlClient.SqlConnectionStringBuilder($effectiveCs)
    }
    catch {
        throw "ABORT (FAIL CLOSED): Failed to parse effective DefaultConnection from '$connSource' (malformed connection string)."
    }

    if (-not $csb.DataSource.Equals('(localdb)\MSSQLLocalDB', [System.StringComparison]::OrdinalIgnoreCase) -or
        -not $csb.InitialCatalog.Equals('RMS', [System.StringComparison]::Ordinal) -or
        $csb.InitialCatalog.StartsWith('RMS_EF_Test_', [System.StringComparison]::OrdinalIgnoreCase) -or
        -not $csb.IntegratedSecurity -or
        -not [string]::IsNullOrWhiteSpace($csb.UserID) -or
        -not [string]::IsNullOrWhiteSpace($csb.Password) -or
        -not [string]::IsNullOrWhiteSpace($csb.AttachDBFilename)) {
        throw "ABORT (FAIL CLOSED): $StageLabel effective connection from '$connSource' does not match required target (localdb)\MSSQLLocalDB / Database=RMS / Windows Integrated Security (no UserID/Password/AttachDBFilename). Resolve overrides explicitly; do not continue."
    }

    Write-Host "$StageLabel target validated ($connSource; env=Development; launchProfile=$launchProfileSummary -> $($csb.DataSource) / Database=$($csb.InitialCatalog), Integrated Security)."
}

# Do not silently overwrite a pre-existing conflicting ASPNETCORE_ENVIRONMENT or DOTNET_ENVIRONMENT
if (-not [string]::IsNullOrWhiteSpace($env:ASPNETCORE_ENVIRONMENT) -and -not $env:ASPNETCORE_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing ASPNETCORE_ENVIRONMENT='$($env:ASPNETCORE_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ENVIRONMENT) -and -not $env:DOTNET_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing DOTNET_ENVIRONMENT='$($env:DOTNET_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'

Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage F'
dotnet run --project RMS-BACKEND --no-launch-profile -- --apply-migrations --adopt-existing-baseline
$adoptExit = $LASTEXITCODE
if ($adoptExit -ne 0) {
    throw "ABORT: Stage F baseline adoption failed (exit code $adoptExit). Inspect diagnostics above; do not force-apply migrations."
}
Write-Host "Stage F PASS: Baseline adoption exited 0." -ForegroundColor Green
```

- **Expected output:** Target validation confirms effective Development configuration (`appsettings.json` -> `appsettings.Development.json` -> User Secrets if configured -> environment overrides; `--no-launch-profile`) resolves to `(localdb)\MSSQLLocalDB` / `Database=RMS` / Integrated Security, and `dotnet run --no-launch-profile` exits `0`. SQL log shows `CREATE TABLE [__EFMigrationsHistory] ...` and one `INSERT INTO [__EFMigrationsHistory]` for `20261125205907_InitialRmsSchema` (`ProductVersion = 10.0.15`), with **no** `CREATE TABLE` DDL for application tables (`InitialRmsSchema.Up()` is not executed).
- **Abort condition:** Wrong repository working directory, missing `RMS-BACKEND.csproj`, conflicting `ASPNETCORE_ENVIRONMENT`/`DOTNET_ENVIRONMENT`, malformed JSON/XML/connection string, mismatched override in `appsettings*.json`/User Secrets/environment, `Baseline adoption refused:` with structural diagnostics, any baseline verifier error, or non-zero exit code. Because `RmsSchemaVerifier.VerifyBaselineAsync` is read-only and history creation runs in a single transaction, `RMS` remains unmodified. **Stop, inspect diagnostics, and do not force-apply migrations.**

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
if ($null -eq (Get-Command -Name 'Assert-RmsMigrationWorkingDirAndTarget' -CommandType Function -ErrorAction SilentlyContinue)) {
    throw "ABORT (FAIL CLOSED): Stage F Assert-RmsMigrationWorkingDirAndTarget helper is not loaded in this session. Execute Stage F in this same session before Stage H."
}
if (-not [string]::IsNullOrWhiteSpace($env:ASPNETCORE_ENVIRONMENT) -and -not $env:ASPNETCORE_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing ASPNETCORE_ENVIRONMENT='$($env:ASPNETCORE_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ENVIRONMENT) -and -not $env:DOTNET_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing DOTNET_ENVIRONMENT='$($env:DOTNET_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'
Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage H'
dotnet run --project RMS-BACKEND --no-launch-profile -- --apply-migrations
$convExit = $LASTEXITCODE
if ($convExit -ne 0) {
    throw "ABORT: Stage H convergence migration failed (exit code $convExit). Keep maintenance mode enabled and follow Section 2 Recovery Plan."
}
Write-Host "Stage H PASS: Convergence migration exited 0." -ForegroundColor Green
```

- **Expected output:** Target validation confirms effective Development configuration (`--no-launch-profile`) resolves to `(localdb)\MSSQLLocalDB` / `Database=RMS` / Integrated Security, and `dotnet run --no-launch-profile` exits `0`. EF Core logs `Applying migration '20261126160943_ConvergeRmsSchema'.`, creates `IX_Employees_DepartmentID` and `IX_Employees_ManagerId`, no-ops safely on pre-existing `LoginAttempts` and `CK_RMS_Employees_EmploymentDate`, and records `20261126160943_ConvergeRmsSchema` (`10.0.15`).
- **Abort condition:** Wrong repository working directory, conflicting environment variables, mismatched effective connection target, non-zero exit code, or SQL exception. **Keep maintenance mode enabled, inspect diagnostics, and follow Section 2 Recovery Plan.**

### Stage I — Verify Both Migration History Entries & Idempotent No-Op Re-Run

Verify both rows in `dbo.__EFMigrationsHistory`, validate the repository working directory and effective Development connection target (`--no-launch-profile`), capture the full output of a second `--apply-migrations` execution (confirming zero migrations were applied via EF Core's `RelationalEventId.MigrationsNotApplied` / `20405` and absence of `Applying migration` / `20402`), and re-verify `dbo.__EFMigrationsHistory` remains identical after the rerun:

```powershell
if ($null -eq (Get-Command -Name 'Assert-RmsMigrationWorkingDirAndTarget' -CommandType Function -ErrorAction SilentlyContinue)) {
    throw "ABORT (FAIL CLOSED): Stage F Assert-RmsMigrationWorkingDirAndTarget helper is not loaded in this session. Execute Stage F in this same session before Stage I."
}
if (-not [string]::IsNullOrWhiteSpace($env:ASPNETCORE_ENVIRONMENT) -and -not $env:ASPNETCORE_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing ASPNETCORE_ENVIRONMENT='$($env:ASPNETCORE_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ENVIRONMENT) -and -not $env:DOTNET_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing DOTNET_ENVIRONMENT='$($env:DOTNET_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'
Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage I'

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

$noopOut  = dotnet run --project RMS-BACKEND --no-launch-profile -- --apply-migrations 2>&1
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
   - Command: `dotnet run --project RMS-BACKEND --no-launch-profile -- --verify-converged-schema`
   - **Strictly read-only:** Dispatched before migration, adoption, seeding, and HTTP startup paths in `Program.cs`. Executes only `RmsSchemaVerifier.VerifyConvergedAsync` (21 read-only `SELECT` queries covering all 9 tables, 57 columns, 9 PKs, 12 FKs, 13 check constraints, 3 defaults, 0 computed columns, 2 sequences, 5 trigger bodies, 18 lookup seed rows, `Employees(Code)` uniqueness, the 8 converged indexes, and unknown-object rejection). It **does not** repair, adopt, migrate, seed, or start the HTTP server.
   - **Exit code contract:**
     - `0`: Zero structural verification errors (`VERIFY_CONVERGED_SCHEMA PASS: Converged RMS schema verified (0 structural errors).` on stdout).
     - `1`: Structural verification errors (`VERIFY_CONVERGED_SCHEMA FAIL: ...` on stderr) or database connection/verification error (`VERIFY_CONVERGED_SCHEMA ERROR: ...` on stderr).
     - `2`: Invalid or contradictory CLI arguments (`VERIFY_CONVERGED_SCHEMA FAILED: ...` on stderr; mutually exclusive with `--apply-migrations`, `--adopt-existing-baseline`, `--allow-disposable-database`, `--provision-initial-hr`, `--seed-demo-data`, or any extra argument).
   - **Explicit effective Development target validation (`--no-launch-profile`):** Because `--verify-converged-schema` verifies whichever database `ConnectionStrings:DefaultConnection` resolves to, Stage J reuses Stage F's `Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage J'` (passing `--no-launch-profile` so no implicit launch profile is inherited), rejects conflicting `ASPNETCORE_ENVIRONMENT`/`DOTNET_ENVIRONMENT` or conflicting connection-string providers (`ConnectionStrings__DefaultConnection`, `SQLCONNSTR_DefaultConnection`, and other .NET aliases) without silently clearing environment overrides or printing secrets, and confirms the effective Development target resolves to `(localdb)\MSSQLLocalDB`, `Database=RMS`, Windows Integrated Security (rejecting any disposable `RMS_EF_Test_*` or non-`RMS` database).
2. **SQL-level data preservation & `RMS-FP-v2` lossless SHA-256 fingerprint verification:**
   - Captures the structured post-adoption SQL snapshot and computes streaming `RMS-FP-v2` lossless SHA-256 table fingerprints using the exact same `Get-RmsAllTableFingerprints` implementation defined in Stage C. (Never compare against superseded `RMS-FP-v1` baselines.)
   - Programmatically asserts `ONLINE`, `MULTI_USER`, exact 2 `__EFMigrationsHistory` rows, `UserTables = 10`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 2`, and exact match against Stage C (`$preState`) across all 9 table row counts, `RMS-FP-v2` SHA-256 data fingerprints, column counts (57 total), schema fingerprints, both sequence `current_value`s, and `Statuses` identity.
   - Persists `$postLog` using the same fail-closed `Save-VerifiedEvidenceFile` helper (temp staging `.incomplete.tmp`, refuse overwrite, non-zero check, exact strict UTF-8 readback verification, atomic `Move-Item`, post-rename readback).

```powershell
# 1. Confirm prerequisite session variables, Stage C helper functions, repository root, outputs directory, and explicit RMS connection target
if ([string]::IsNullOrWhiteSpace($runTs)) {
    throw "ABORT: `$runTs is not set in this PowerShell session. Run Stage C in this same session (or explicitly set `$runTs and reload `$preStatePath) before Stage J."
}
if ($null -eq (Get-Command -Name 'Get-RmsAllTableFingerprints' -CommandType Function -ErrorAction SilentlyContinue) -or
    $null -eq (Get-Command -Name 'Save-VerifiedEvidenceFile' -CommandType Function -ErrorAction SilentlyContinue) -or
    $script:RmsFingerprintVersion -ne 'RMS-FP-v2' -or
    $null -eq $script:RmsExpectedTableColumns) {
    throw "ABORT (FAIL CLOSED): Stage C RMS-FP-v2 fingerprinting and evidence-persistence functions are not loaded in this session. Execute Stage C in this same PowerShell session before Stage J."
}
if ($null -eq (Get-Command -Name 'Assert-RmsMigrationWorkingDirAndTarget' -CommandType Function -ErrorAction SilentlyContinue)) {
    throw "ABORT (FAIL CLOSED): Stage F Assert-RmsMigrationWorkingDirAndTarget helper is not loaded in this session. Execute Stage F in this same PowerShell session before Stage J."
}
if ($null -eq $preState) {
    if (-not [string]::IsNullOrWhiteSpace($preStatePath) -and (Test-Path -LiteralPath $preStatePath -PathType Leaf)) {
        $expectedStageCMetrics = [ordered]@{
            UserTables                = 9
            DisabledOrUntrustedChecks = 0
            DisabledTriggers          = 0
            TotalChecks               = 13
            TotalTriggers             = 5
            ConvergedEmpIndexes       = 0
        }
        $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
        try {
            $loadedRaw = [System.IO.File]::ReadAllText($preStatePath, $utf8Strict)
            $loaded    = $loadedRaw | ConvertFrom-Json -ErrorAction Stop
        }
        catch {
            throw "ABORT (FAIL CLOSED): Failed reading or deserializing Stage C baseline '$preStatePath' ($($_.Exception.Message))."
        }
        if ($loaded.FingerprintVersion -ne $script:RmsFingerprintVersion) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath FingerprintVersion '$($loaded.FingerprintVersion)' does not match expected '$($script:RmsFingerprintVersion)'. Refusing cross-version comparison."
        }
        if ($null -eq $loaded.Meta -or $null -eq $loaded.Metrics -or $null -eq $loaded.Tables -or $null -eq $loaded.Sequences -or $null -eq $loaded.Ident) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath is missing required top-level section(s)."
        }
        $preState = [ordered]@{
            FingerprintVersion = [string]$loaded.FingerprintVersion
            Meta               = [ordered]@{}
            Metrics            = [ordered]@{}
            Tables             = [ordered]@{}
            Sequences          = [ordered]@{}
            Ident              = [ordered]@{}
        }

        # Validate reloaded original Meta section
        foreach ($mp in @($loaded.Meta.PSObject.Properties)) {
            if ($null -eq $mp.Value -or -not ($mp.Value -is [string])) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath Meta.$($mp.Name) is null or non-string."
            }
            $preState.Meta[$mp.Name] = [string]$mp.Value
        }
        if (-not $preState.Meta.Contains('CapturedUtc') -or [string]::IsNullOrWhiteSpace($preState.Meta['CapturedUtc'])) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath Meta.CapturedUtc is missing or empty."
        }
        if (-not $preState.Meta.Contains('DatabaseState') -or $preState.Meta['DatabaseState'] -ne 'ONLINE') {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath Meta.DatabaseState must equal 'ONLINE' (got '$($preState.Meta['DatabaseState'])')."
        }
        if (-not $preState.Meta.Contains('UserAccess') -or $preState.Meta['UserAccess'] -ne 'MULTI_USER') {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath Meta.UserAccess must equal 'MULTI_USER' (got '$($preState.Meta['UserAccess'])')."
        }
        if (-not $preState.Meta.Contains('EFHistory') -or $preState.Meta['EFHistory'] -ne 'NULL') {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath Meta.EFHistory must equal 'NULL' (got '$($preState.Meta['EFHistory'])')."
        }

        # Validate reloaded original Metrics section (exact 6 keys, integer types, Stage C pre-adoption invariants)
        $loadedMetricProps = @($loaded.Metrics.PSObject.Properties)
        if ($loadedMetricProps.Count -ne $expectedStageCMetrics.Count) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath Metrics key count ($($loadedMetricProps.Count)) does not match expected $($expectedStageCMetrics.Count)."
        }
        foreach ($mp in $loadedMetricProps) {
            $mName = $mp.Name
            $mVal  = $mp.Value
            if (-not $expectedStageCMetrics.Contains($mName)) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath contains unexpected metric key '$mName'."
            }
            if ($null -eq $mVal -or -not ($mVal -is [int] -or $mVal -is [long])) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath metric '$mName' has non-integer or malformed value '$mVal'."
            }
            $mInt = [int]$mVal
            if ($mInt -ne $expectedStageCMetrics[$mName]) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath metric '$mName' value ($mInt) violates accepted Stage C pre-adoption invariant ($($expectedStageCMetrics[$mName]))."
            }
            $preState.Metrics[$mName] = $mInt
        }
        foreach ($reqMetric in $expectedStageCMetrics.Keys) {
            if (-not $preState.Metrics.Contains($reqMetric)) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath missing required metric '$reqMetric'."
            }
        }

        # Validate reloaded original Tables (9 tables / 57 columns)
        $loadedTableProps = @($loaded.Tables.PSObject.Properties)
        if ($loadedTableProps.Count -ne $script:RmsExpectedTableColumns.Count) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath table count ($($loadedTableProps.Count)) does not match expected $($script:RmsExpectedTableColumns.Count)."
        }
        $loadedTotalCols = 0
        foreach ($prop in $loadedTableProps) {
            $tName = $prop.Name
            $tVal  = $prop.Value
            if (-not $script:RmsExpectedTableColumns.Contains($tName)) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath contains unexpected table '$tName'."
            }
            $expCols = $script:RmsExpectedTableColumns[$tName]
            if ($null -eq $tVal -or
                $null -eq $tVal.RowCount -or -not ($tVal.RowCount -is [int] -or $tVal.RowCount -is [long]) -or [int64]$tVal.RowCount -lt 0 -or
                $null -eq $tVal.ColumnCount -or -not ($tVal.ColumnCount -is [int] -or $tVal.ColumnCount -is [long]) -or [int]$tVal.ColumnCount -ne $expCols -or
                [string]$tVal.FormatVersion -ne $script:RmsFingerprintVersion -or
                [string]$tVal.Sha256 -notmatch '^[0-9a-f]{64}$' -or
                [string]$tVal.SchemaSha256 -notmatch '^[0-9a-f]{64}$') {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath contains invalid RMS-FP-v2 fingerprint metadata for table '$tName'."
            }
            $loadedTotalCols += [int]$tVal.ColumnCount
            $preState.Tables[$tName] = [ordered]@{
                FormatVersion = [string]$tVal.FormatVersion
                RowCount      = [int64]$tVal.RowCount
                ColumnCount   = [int]$tVal.ColumnCount
                Sha256        = [string]$tVal.Sha256
                SchemaSha256  = [string]$tVal.SchemaSha256
            }
        }
        if ($loadedTotalCols -ne 57) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath total column count ($loadedTotalCols) does not match expected 57."
        }

        # Validate reloaded original Sequences and Statuses identity
        foreach ($sp in @($loaded.Sequences.PSObject.Properties)) {
            if ($null -eq $sp.Value -or -not ($sp.Value -is [int] -or $sp.Value -is [long])) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath sequence '$($sp.Name)' has non-integer or malformed value."
            }
            $preState.Sequences[$sp.Name] = [long]$sp.Value
        }
        foreach ($reqSeq in @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')) {
            if (-not $preState.Sequences.Contains($reqSeq)) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath missing required sequence '$reqSeq'."
            }
        }
        if ($preState.Sequences.Count -ne 2) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath sequence count ($($preState.Sequences.Count)) does not match expected 2."
        }
        foreach ($ip in @($loaded.Ident.PSObject.Properties)) {
            if ($null -eq $ip.Value -or -not ($ip.Value -is [int] -or $ip.Value -is [long])) {
                throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath identity '$($ip.Name)' has non-integer or malformed value."
            }
            $preState.Ident[$ip.Name] = [long]$ip.Value
        }
        if (-not $preState.Ident.Contains('Statuses')) {
            throw "ABORT (FAIL CLOSED): Reloaded `$preStatePath missing required IDENT.Statuses value."
        }
    }
    else {
        throw "ABORT: Stage C `$preState (and `$preStatePath) is unavailable. Cannot perform structured pre/post comparison."
    }
}
if ($preState.FingerprintVersion -ne $script:RmsFingerprintVersion) {
    throw "ABORT (FAIL CLOSED): In-memory `$preState.FingerprintVersion '$($preState.FingerprintVersion)' does not match '$($script:RmsFingerprintVersion)'. Refusing cross-version comparison."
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

# Validate environment and actual effective Development connection target without silently clearing or printing overrides
if (-not [string]::IsNullOrWhiteSpace($env:ASPNETCORE_ENVIRONMENT) -and -not $env:ASPNETCORE_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing ASPNETCORE_ENVIRONMENT='$($env:ASPNETCORE_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ENVIRONMENT) -and -not $env:DOTNET_ENVIRONMENT.Equals('Development', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "ABORT (FAIL CLOSED): Pre-existing DOTNET_ENVIRONMENT='$($env:DOTNET_ENVIRONMENT)' conflicts with required 'Development'. Resolve explicitly; do not continue."
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'
Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage J'

# 2. Execute mandatory read-only structural verifier (RmsSchemaVerifier.VerifyConvergedAsync) with explicit --no-launch-profile
Write-Host "Running read-only structural verifier (--no-launch-profile) against validated Development target (localdb)\MSSQLLocalDB / Database=RMS (Integrated Security)..."
$structOut  = dotnet run --project RMS-BACKEND --no-launch-profile -- --verify-converged-schema 2>&1
$structExit = $LASTEXITCODE

$structOut | ForEach-Object { Write-Host $_ }
if ($structExit -ne 0) {
    throw "ABORT: Stage J read-only structural verifier (--verify-converged-schema) failed (exit code $structExit). Post-adoption log was NOT written. Do NOT reopen writes; inspect diagnostics above or execute Section 2 Recovery Plan."
}
$structText = ($structOut | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
if ($structText -notmatch 'VERIFY_CONVERGED_SCHEMA PASS') {
    throw "ABORT: Stage J read-only structural verifier exited 0 but did not emit 'VERIFY_CONVERGED_SCHEMA PASS'. Post-adoption log was NOT written."
}
Write-Host "Layer 1/2 PASS: Full structural verification (RmsSchemaVerifier.VerifyConvergedAsync) passed with 0 errors." -ForegroundColor Green

# 3. Capture SQL post-adoption metrics and compute streaming RMS-FP-v2 lossless SHA-256 fingerprints across all 9 tables
$postQuery = @"
SET NOCOUNT ON;
SELECT N'META|DatabaseState|' + (state_desc COLLATE DATABASE_DEFAULT) FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|UserAccess|' + (user_access_desc COLLATE DATABASE_DEFAULT) FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'HIST|' + (MigrationId COLLATE DATABASE_DEFAULT) + N'|' + (ProductVersion COLLATE DATABASE_DEFAULT) FROM dbo.__EFMigrationsHistory
UNION ALL SELECT N'METRIC|UserTables|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT N'METRIC|DisabledOrUntrustedChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT N'METRIC|DisabledTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT N'METRIC|TotalChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints
UNION ALL SELECT N'METRIC|TotalTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT N'METRIC|ConvergedEmpIndexes|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId')
UNION ALL SELECT N'SEQ|' + (name COLLATE DATABASE_DEFAULT) + N'|' + CAST(CAST(current_value AS bigint) AS nvarchar(30)) FROM sys.sequences WHERE is_ms_shipped = 0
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

# 4. Validate all Stage C/J metric, row-count, RMS-FP-v2 SHA-256 fingerprint, sequence, identity, and migration-history assertions
$postState = [ordered]@{
    FingerprintVersion = $script:RmsFingerprintVersion
    Meta               = [ordered]@{}
    History            = @()
    Metrics            = [ordered]@{}
    Tables             = [ordered]@{}
    Sequences          = [ordered]@{}
    Ident              = [ordered]@{}
}

foreach ($line in $postLines) {
    $p = $line -split '\|'
    switch ($p[0]) {
        'META' {
            if ($p.Count -ne 3) { throw "ABORT: Stage J malformed META record '$line'." }
            if ($postState.Meta.Contains($p[1])) { throw "ABORT: Stage J duplicate META key '$($p[1])'." }
            $postState.Meta[$p[1]] = $p[2]
        }
        'HIST' {
            if ($p.Count -ne 3) { throw "ABORT: Stage J malformed HIST record '$line'." }
            $postState.History += "$($p[1])|$($p[2])"
        }
        'METRIC' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') { throw "ABORT: Stage J malformed METRIC record '$line'." }
            if ($postState.Metrics.Contains($p[1])) { throw "ABORT: Stage J duplicate METRIC key '$($p[1])'." }
            $postState.Metrics[$p[1]] = [int]$p[2]
        }
        'SEQ' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') { throw "ABORT: Stage J malformed SEQ record '$line'." }
            if ($postState.Sequences.Contains($p[1])) { throw "ABORT: Stage J duplicate SEQ key '$($p[1])'." }
            $postState.Sequences[$p[1]] = [long]$p[2]
        }
        'IDENT' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') { throw "ABORT: Stage J malformed IDENT record '$line'." }
            if ($postState.Ident.Contains($p[1])) { throw "ABORT: Stage J duplicate IDENT key '$($p[1])'." }
            $postState.Ident[$p[1]] = [long]$p[2]
        }
        default {
            throw "ABORT: Stage J unexpected SQL output line '$line'. Post-adoption log was NOT written."
        }
    }
}

$fpConnString     = "Server=(localdb)\MSSQLLocalDB;Database=RMS;Integrated Security=True;ApplicationIntent=ReadOnly;Pooling=false;"
$postState.Tables = Get-RmsAllTableFingerprints -ConnectionString $fpConnString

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
    if (-not $postState.Metrics.Contains($k)) {
        $postFailures += "Missing METRIC.$k"
    }
    elseif ($postState.Metrics[$k] -ne $expectedPostMetrics[$k]) {
        $postFailures += "METRIC.$k expected $($expectedPostMetrics[$k]), got $($postState.Metrics[$k])"
    }
}

$totalVerifiedCols = 0
foreach ($tbl in @($script:RmsExpectedTableColumns.Keys | Sort-Object)) {
    if (-not $preState.Tables.Contains($tbl)) {
        $postFailures += "Missing pre-adoption TABLE.$tbl fingerprint record"
        continue
    }
    if (-not $postState.Tables.Contains($tbl)) {
        $postFailures += "Missing post-adoption TABLE.$tbl fingerprint record"
        continue
    }
    $preT  = $preState.Tables[$tbl]
    $postT = $postState.Tables[$tbl]
    $expC  = $script:RmsExpectedTableColumns[$tbl]
    if ($postT.FormatVersion -ne $preT.FormatVersion -or $postT.FormatVersion -ne $script:RmsFingerprintVersion) {
        $postFailures += "TABLE.$tbl fingerprint format version mismatch: pre=$($preT.FormatVersion), post=$($postT.FormatVersion), expected=$($script:RmsFingerprintVersion)"
    }
    if ($postT.ColumnCount -ne $preT.ColumnCount -or $postT.ColumnCount -ne $expC) {
        $postFailures += "TABLE.$tbl column count mismatch: pre=$($preT.ColumnCount), post=$($postT.ColumnCount), expected=$expC"
    }
    if ($postT.SchemaSha256 -notmatch '^[0-9a-f]{64}$' -or $postT.SchemaSha256 -ne $preT.SchemaSha256) {
        $postFailures += "TABLE.$tbl schema fingerprint changed: pre=$($preT.SchemaSha256), post=$($postT.SchemaSha256)"
    }
    if ($postT.RowCount -ne $preT.RowCount) {
        $postFailures += "TABLE.$tbl row count changed: pre=$($preT.RowCount), post=$($postT.RowCount)"
    }
    if ($postT.Sha256 -notmatch '^[0-9a-f]{64}$' -or $postT.Sha256 -ne $preT.Sha256) {
        $postFailures += "TABLE.$tbl SHA-256 fingerprint changed: pre=$($preT.Sha256), post=$($postT.Sha256)"
    }
    $totalVerifiedCols += $postT.ColumnCount
}
if ($postState.Tables.Count -ne $preState.Tables.Count -or $postState.Tables.Count -ne $script:RmsExpectedTableColumns.Count) {
    $postFailures += "Table fingerprint count mismatch: pre=$($preState.Tables.Count), post=$($postState.Tables.Count), expected=$($script:RmsExpectedTableColumns.Count)"
}
if ($totalVerifiedCols -ne 57) {
    $postFailures += "Total verified column count mismatch: expected 57, got $totalVerifiedCols"
}

foreach ($seq in @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')) {
    if (-not $postState.Sequences.Contains($seq)) {
        $postFailures += "Missing post-adoption SEQ.$seq"
    }
    elseif ($postState.Sequences[$seq] -ne $preState.Sequences[$seq]) {
        $postFailures += "SEQ.$seq current_value changed: pre=$($preState.Sequences[$seq]), post=$($postState.Sequences[$seq])"
    }
}
if ($postState.Sequences.Count -ne $preState.Sequences.Count) {
    $postFailures += "Sequence count mismatch: pre=$($preState.Sequences.Count), post=$($postState.Sequences.Count)"
}

if (-not $postState.Ident.Contains('Statuses')) {
    $postFailures += "Missing post-adoption IDENT.Statuses"
}
elseif ($postState.Ident['Statuses'] -ne $preState.Ident['Statuses']) {
    $postFailures += "IDENT.Statuses changed: pre=$($preState.Ident['Statuses']), post=$($postState.Ident['Statuses'])"
}

if ($postFailures.Count -gt 0) {
    Write-Host "Stage J pre/post comparison failures:" -ForegroundColor Red
    $postFailures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    throw "ABORT: Stage J SQL/fingerprint post-adoption verification failed ($($postFailures.Count) discrepancy/discrepancies). Post-adoption log was NOT written. Do NOT reopen writes; execute Section 2 Recovery Plan."
}

# 5. Persist accepted post-adoption log via temp staging + exact strict UTF-8 readback + atomic rename ONLY after both layers succeed
$postTableLines = foreach ($tbl in $script:RmsExpectedTableColumns.Keys) {
    $t = $postState.Tables[$tbl]
    "TABLE|$tbl|$($t.RowCount)|$($t.FormatVersion)|$($t.ColumnCount)|$($t.Sha256)|$($t.SchemaSha256)"
}
$postText = (@(
    "STRUCTURAL_VERIFIER|TARGET=(localdb)\MSSQLLocalDB/RMS|EXIT=$structExit|RESULT=VERIFY_CONVERGED_SCHEMA PASS",
    "FP_VERSION|$($script:RmsFingerprintVersion)"
) + $postLines + $postTableLines) -join [Environment]::NewLine

Save-VerifiedEvidenceFile -DestinationPath $postLog -Content $postText
Write-Host $postText
Write-Host "Layer 2/2 PASS: All expected row counts, sequences, identity values, and versioned lossless SHA-256 table fingerprints (RMS-FP-v2) matched between the pre- and post-adoption snapshots." -ForegroundColor Green

# 6. Overall Stage J PASS only after both mandatory layers and verified evidence persistence succeed
Write-Host "Stage J PASS: Full structural verification (RmsSchemaVerifier.VerifyConvergedAsync), SQL metrics, and RMS-FP-v2 lossless SHA-256 pre/post table fingerprint comparisons all matched; post-adoption log written and readback-verified ($postLog)." -ForegroundColor Green
```

- **Expected output:**
  - Read-only structural verifier (`dotnet run --project RMS-BACKEND --no-launch-profile -- --verify-converged-schema` against validated `(localdb)\MSSQLLocalDB` / `Database=RMS`) exits `0` and emits `VERIFY_CONVERGED_SCHEMA PASS: Converged RMS schema verified (0 structural errors).`
  - Every SQL and `RMS-FP-v2` programmatic assertion passes (`ONLINE`, `MULTI_USER`, exact 2 history rows, `UserTables = 10`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 2`; all 9 table row counts, `RMS-FP-v2` SHA-256 data fingerprints, 57 column counts, and schema fingerprints match Stage C; both sequences and `Statuses` identity match Stage C).
  - `$postLog` passes atomic staging, non-zero check, exact strict UTF-8 readback, atomic rename, and post-rename readback, and green `Stage J PASS` prints only after both layers and evidence persistence succeed.
- **Abort condition:** Wrong repository root or invalid connection target, missing Stage C helper functions or `$preState`, non-zero exit code from `--verify-converged-schema` (`1` structural/connection error, `2` invalid/contradictory arguments), missing `VERIFY_CONVERGED_SCHEMA PASS`, non-zero `sqlcmd` exit code, unsupported SQL column type, malformed output, any metric/history/table/fingerprint/sequence/identity discrepancy, or any evidence-file write/readback failure. **Post-adoption log is not finalized; do not reopen writes; execute Section 2 Recovery Plan.**

### Stage K — Run Application Smoke Tests (Pre-Startup Target Guard, Post-Startup External Isolation Proof & Read/Write Separation)

Keep external user traffic **externally blocked** throughout Stage K. Based on inspection of the RMS backend source code (`Program.cs`, `BearerSessionHandler.cs`, `AuthController.cs`, `SessionService.cs`, `LoginAttemptGuard.cs`, `EmployeesController.cs`, `LeaveBalanceController.cs`, and `TransactionsController.cs`), `RMS-BACKEND` has **no built-in maintenance-mode middleware**; Stage K therefore enforces (1) Stage A external-isolation confirmation, (2) explicit launch-profile & effective Development connection-target validation before host startup, (3) deterministic backend startup with that exact launch profile under active external isolation, (4) fresh independent external isolation probes **while the listener is actually running** before any smoke tests, and (5) strict separation between read-only checks and write-producing authentication endpoints.

#### Mandatory Pre-Startup Gates & Post-Startup Live External Isolation Probe (Fail-Closed)

*(Verified from `RMS-BACKEND/Properties/launchSettings.json`: the repository defines two `commandName = "Project"` profiles — `http` (`applicationUrl: "http://localhost:5190"`, `ASPNETCORE_ENVIRONMENT: "Development"`, matching `README.md` and `FrontEnd/.env.development`) and `https` (`applicationUrl: "https://localhost:7167;http://localhost:5190"`, `ASPNETCORE_ENVIRONMENT: "Development"`). Stage K explicitly selects and validates profile `http` so startup never relies implicitly on profile ordering. If an operator intentionally uses `https` instead, they MUST update both `-LaunchProfileName` in the guard and `--launch-profile` in `dotnet run` identically and probe both `7167` and `5190`.)*

1. **Gate 1 — Confirm Stage A external isolation before proceeding:**
   - Confirm Stage A's external ingress isolation gate (`$ingressIsolationRecord`) passed and that the recorded external controls blocking **both** public gateway ingress and direct backend listener ports (`5190`/`7167` and any configured custom ports) are **still active**.
   - **Fail-closed:** If Stage A ingress identity, control configuration, or external verification is missing or unconfirmed, **ABORT and prohibit starting `RMS-BACKEND`.**
2. **Gate 2 — Validate exact Stage K launch profile & effective Development connection target BEFORE starting `RMS-BACKEND`:**
   - Run the fail-closed target guard below in the same PowerShell session. It confirms `Assert-RmsMigrationWorkingDirAndTarget` is loaded, verifies that profile `'http'` exists in `RMS-BACKEND/Properties/launchSettings.json` with `commandName = "Project"` and a non-empty `applicationUrl` (`http://localhost:5190`), and validates the effective Development configuration—including the `'http'` launch-profile environment variables—resolves to `(localdb)\MSSQLLocalDB`, `Database=RMS`, Windows Integrated Security, with no `UserID`, `Password`, `AttachDBFilename`, or test/alternate database target.
   - **Fail-closed:** If profile selection or effective configuration cannot be established, **ABORT before backend startup.**

```powershell
if ($null -eq (Get-Command -Name 'Assert-RmsMigrationWorkingDirAndTarget' -CommandType Function -ErrorAction SilentlyContinue)) {
    throw "ABORT (FAIL CLOSED): Stage F Assert-RmsMigrationWorkingDirAndTarget helper is not loaded in this session. Load Stage F helper definitions before starting RMS-BACKEND in Stage K."
}

$stageKLaunchProfile = 'http'
$launchSettingsPath  = Join-Path (Get-Location).Path 'RMS-BACKEND\Properties\launchSettings.json'
if (-not (Test-Path -LiteralPath $launchSettingsPath -PathType Leaf)) {
    throw "ABORT (FAIL CLOSED): Cannot locate '$launchSettingsPath' to validate Stage K launch profile '$stageKLaunchProfile'. Do NOT start RMS-BACKEND."
}
try {
    $launchCfg = ([System.IO.File]::ReadAllText($launchSettingsPath, (New-Object System.Text.UTF8Encoding($false, $true)))) | ConvertFrom-Json -ErrorAction Stop
}
catch {
    throw "ABORT (FAIL CLOSED): Failed reading or parsing '$launchSettingsPath' (malformed JSON or unreadable file; raw contents redacted). Do NOT start RMS-BACKEND."
}
$profileProp = if ($null -ne $launchCfg.profiles) {
    $launchCfg.profiles.PSObject.Properties | Where-Object { $_.Name -ceq $stageKLaunchProfile } | Select-Object -First 1
} else { $null }
if ($null -eq $profileProp -or $null -eq $profileProp.Value -or
    [string]$profileProp.Value.commandName -ine 'Project' -or
    [string]::IsNullOrWhiteSpace([string]$profileProp.Value.applicationUrl)) {
    throw "ABORT (FAIL CLOSED): Stage K launch profile '$stageKLaunchProfile' is missing, not commandName='Project', or has no applicationUrl in '$launchSettingsPath'. Do NOT start RMS-BACKEND."
}

Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage K' -UseLaunchProfile -LaunchProfileName 'http'
Write-Host "Stage K Gate 2 PASS: Launch profile '$stageKLaunchProfile' (applicationUrl='$($profileProp.Value.applicationUrl)') and effective Development RMS target verified. Start RMS-BACKEND only with --launch-profile $stageKLaunchProfile." -ForegroundColor Green
```

3. **Start `RMS-BACKEND` under active external isolation using the exact validated launch profile (`http`):**
   - Run the backend only after Gates 1 and 2 pass, using the exact same launch profile (`--launch-profile http`, preserving `applicationUrl = http://localhost:5190`), while keeping public ingress and direct backend exposure blocked, and confirm clean startup with zero EF Core or SQL Server exceptions:

```powershell
dotnet run --project RMS-BACKEND --launch-profile http
$stageKAppExit = $LASTEXITCODE
if ($stageKAppExit -ne 0) {
    throw "ABORT: Stage K RMS-BACKEND host exited non-zero (exit code $stageKAppExit). Keep external ingress isolation ENABLED and investigate."
}
```

4. **IMMEDIATELY after `RMS-BACKEND` is actively listening — BEFORE running Phase K.1 or Phase K.2 smoke tests:**
   - Perform a **fresh, operator-observed independent external probe** from a separate external client / network path (NOT solely `localhost`) against **BOTH**:
     1. The **public gateway / reverse proxy** target.
     2. The **active direct backend listener** matching the validated profile's `applicationUrl` (`5190` HTTP for `http`, plus `7167` HTTPS if `https` was selected, and any configured custom ports).
   - Confirm that **normal external users remain blocked on both paths** while **only the authorized operator testing path** is permitted.
   - Record the **Stage K post-startup probe observation, exact UTC timestamp, outcome, and operator identity** in `$ingressIsolationRecord` / the change record **separately** from Stage A's pre-adoption observation (do not overwrite Stage A evidence; remember that a PowerShell variable does not independently prove network behavior).
   - **IMMEDIATE FAIL-CLOSED ABORT:** If **either** the public gateway or the active direct backend listener permits normal user access, **immediately abort smoke testing, stop `RMS-BACKEND` safely, keep external maintenance isolation enabled, and investigate.** Do **not** proceed to Phase K.1, Phase K.2, or Stage L.

#### Phase K.1 — Strictly Read-Only Smoke Tests (Zero Database Writes)

*(Proceed ONLY after Stage A isolation, Stage K Gate 2 target/profile validation, backend startup with `--launch-profile http`, and the Stage K post-startup independent external isolation probe above have ALL passed on BOTH public gateway and active direct backend listener.)*

1. **Unauthenticated read-only endpoint check (Development):** Request `GET /swagger/v1/swagger.json` from the authorized operator testing path and confirm HTTP `200` (verifies HTTP pipeline without executing any database writes; `Program.cs` has no write-producing request-audit middleware).
2. **Authenticated read-only endpoint checks (ONLY if a pre-existing approved test Bearer session token already exists):**
   - `BearerSessionHandler.HandleAuthenticateAsync` queries `dbo.AuthSessions` with `AsNoTracking()` and performs **zero database writes**.
   - **Do NOT call `POST /api/auth/login` during Phase K.1.** Only if a pre-existing, non-revoked, approved test Bearer token is already available, verify read-only `GET` endpoints against the converged database:
     - `GET /api/auth/me` (read-only session + employee lookup)
     - `GET /api/employees` (HR role; read-only employee listing)
     - `GET /api/leavebalance/my-balance` and `GET /api/leavebalance/all` (HR/Board; read-only leave balances)
     - `GET /api/transactions/my-requests` and `GET /api/transactions/all` (HR/Board; read-only transaction history)
3. **Isolated automated test suites:** Confirm the full automated suites remain green (`dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj` — targets uniquely named disposable `RMS_EF_Test_*` databases only — and `npm test` in `FrontEnd/`).

#### Phase K.2 — Optional Write-Producing Authentication Smoke Test (Explicitly Modifies Database)

> **WARNING — NOT READ-ONLY:** The following authentication endpoints write to the primary `RMS` database:
> - `POST /api/auth/login` writes (`INSERT`/`UPDATE`) to `dbo.LoginAttempts` via `LoginAttemptGuard.TryAcquireAsync`; on successful login it deletes the attempt row via `ClearAsync` and `INSERT`s a new session row into `dbo.AuthSessions` via `SessionService.IssueAsync`; on failed login it leaves an incremented attempt/lockout row in `dbo.LoginAttempts`.
> - `POST /api/auth/logout` `UPDATE`s `RevokedUtc` on the session row in `dbo.AuthSessions` via `SessionService.RevokeAsync`.
> - `POST /api/auth/change-password` `UPDATE`s `dbo.Employees.Password` and revokes active `dbo.AuthSessions` rows (**PROHIBITED during smoke tests**).

If the change record authorizes a live authentication smoke test:

1. **Run ONLY after Stage J has completely passed and `$postLog` has been verified and finalized.** Any `POST /api/auth/login` or `POST /api/auth/logout` call modifies `dbo.AuthSessions` (and potentially `dbo.LoginAttempts`), so Stage J's `RMS-FP-v2` fingerprint comparison against Stage C must already be closed before Phase K.2 begins.
2. **Use ONLY a dedicated, pre-approved test account** (never a real employee's live credentials). If no dedicated approved test account exists, **skip Phase K.2** and note in the change record that interactive login verification is deferred to post-maintenance validation.
3. Call `POST /api/auth/login` with the dedicated test account, optionally verify the read-only `GET` endpoints listed in Phase K.1 using the returned Bearer token, and then call `POST /api/auth/logout` to cleanly revoke the test session.
4. **Do NOT execute ad-hoc/unplanned SQL `DELETE` cleanup** against `dbo.AuthSessions` or `dbo.LoginAttempts` to erase smoke-test rows. Record the Phase K.2 test account identifier, timestamps, and resulting `AuthSessions` / `LoginAttempts` write activity in the change record **separately** from the Stage C / Stage J pre/post data-preservation evidence.

### Stage L — Exit Maintenance Mode, Sign-Off & Archive Evidence

Disable external ingress isolation and reopen normal public/frontend access **only after** Stages J and K pass cleanly, the ingress isolation record contains **BOTH** Stage A pre-adoption evidence **and** Stage K post-startup active-listener probe evidence, explicit approver authorization is recorded, and the auditable sign-off checklist below is completed and archived in the change record:

| Sign-Off / Evidence Item | Required Value / Record |
| --- | --- |
| **External Ingress Isolation Architecture & Control** | Ingress architecture, exact control/rule identity, public gateway target, direct backend host/listener & custom ports, authorized operator source, independent external test client/network path |
| **Stage A Pre-Adoption Isolation Evidence** | Public gateway independent external probe observation, direct-listener policy verification, UTC timestamp, operator identity, PASS |
| **Stage K Post-Startup Active-Listener Isolation Evidence** | Fresh independent external probe of **BOTH** public gateway and active direct backend listener (`5190`/`7167`/custom) *after* backend startup and *before* smoke tests, separate UTC timestamp, operator identity, PASS |
| **Stage C Original Baseline** | `$preLog`, `$preStatePath` (`RMS-FP-v2`), capture UTC timestamp |
| **Stage D Fresh Backup Pair & Manifest** | `$primaryBak`, `$secondaryBak`, SHA-256 (`$hPrimary` == `$hSecondary`), `$backupManifestPath`, Stage E dual `RESTORE VERIFYONLY` PASS |
| **Physical Storage Independence Attestation** | `$storageAttestation` + operator hardware/UNC topology verification notes |
| **Stage J Dual Verification** | Layer 1 (`--verify-converged-schema` exit `0` / `PASS`) + Layer 2 (`$postLog`, `RMS-FP-v2` 9 tables / 57 cols match) — OR `N/A — Rolled Back` when reopening after Section 2 Recovery Step 3 Parity PASS |
| **Stage K.1 Read-Only Smoke Results** | Startup result, `GET /swagger/v1/swagger.json`, authenticated read-only `GET` results (if token existed), `dotnet test` / `npm test` status |
| **Stage K.2 Write-Producing Auth Test** | Executed (`Yes` / `No`); if `Yes`: exact endpoints (`login`/`logout`), dedicated test account ID, UTC timestamps, log reference |
| **Recovery / Rollback Status** | `Not Required` OR `Executed & Recovery Parity PASS` (`RMS_recovery_verification_<ts>.json` / `.txt`) |
| **Operator Sign-Off** | Name: `________________`, Role: `________________`, UTC Timestamp: `________________` |
| **Change Approver Sign-Off** | Name: `________________`, Role: `________________`, UTC Timestamp: `________________` |
| **Public Traffic Reopen Authorization & Timestamp** | Explicit approver authorization recorded (`Authorized to remove external ingress isolation and reopen traffic: Yes / No`) + exact UTC timestamp external isolation removed and normal traffic reopened: `________________` |

---

## 2. Recovery Plan (Hardened Backup-Restore Rollback Procedure)

Because both `20261125205907_InitialRmsSchema` and `20261126160943_ConvergeRmsSchema` are intentionally **non-reversible** (`Down()` throws `NotSupportedException`), rollback **must** use verified backup restoration from the current change window's Stage D backup pair.

> **PROHIBITED:** Never run `dotnet ef database update 0`, `EnsureCreated()`, or `EnsureDeleted()` against `RMS`, and never restore an unverified, stale, or historical backup (including `RMS_pre_live_adoption_20261126_191403.bak`).

### Handling Failures by Stage (Complete Failure Matrix)

| Failure Stage | DB Possibly Modified? | Maintenance Mode Remains Enabled? | Authoritative Backup Pair | Restore Required? | App Restart Permitted? | Evidence to Retain |
| --- | --- | --- | --- | --- | --- | --- |
| **Stages A–E (Pre-Adoption)** | No | Yes | Fresh Stage D pair (if D–E reached) | No | Only if change window aborted cleanly without DB changes | Stage A–E logs, `$ingressIsolationRecord`, Stage C baseline (if run) |
| **Stage F (Baseline Adoption)** | No (`VerifyBaselineAsync` is read-only; history create/insert is single-tx) | Yes | Fresh Stage D pair (`$backupManifestPath`) | No if `OBJECT_ID(N'dbo.__EFMigrationsHistory',N'U') IS NULL`; Yes if unexpected external change | Only after confirming unmodified or full rollback + Step 3 PASS | Stage C baseline, Stage D manifest, Stage F diagnostics |
| **Stage G (Baseline History Verification)** | Yes (`__EFMigrationsHistory` may be inconsistent) | Yes | Fresh Stage D pair (`$backupManifestPath`) | Yes (execute Step 2 + Step 3) | **NO** until Step 3 Recovery Parity PASS | Stage C baseline, Stage D manifest, Stage F/G output |
| **Stage H (Convergence Migration)** | Yes (partial DDL or applied migration) | Yes | Fresh Stage D pair (`$backupManifestPath`) | Yes (or idempotent rerun only for clean env failure before DB corruption) | **NO** until Stage J PASS or Step 3 Recovery Parity PASS | Stage C baseline, Stage D manifest, Stage H SQL error & `__EFMigrationsHistory` |
| **Stage I (History & Idempotent No-Op Rerun)** | Yes (database already migrated; history or rerun anomaly) | Yes | Fresh Stage D pair (`$backupManifestPath`) | Yes if history mutated/inconsistent or unexpected migration ran | **NO** until resolved + Stage J PASS or Step 3 Recovery Parity PASS | Stage C baseline, Stage D manifest, Stage H/I full transcripts |
| **Stage J (Structural / `RMS-FP-v2` Verification)** | Yes (migrated schema or data discrepancy) | Yes | Fresh Stage D pair (`$backupManifestPath`) | Yes (execute Step 2 + Step 3) | **NO** until Step 3 Recovery Parity PASS | Stage C baseline, Stage D manifest, Stage J failure diagnostics |
| **Stage K.1 (Strictly Read-Only Smoke Failure)** | Yes (already migrated & verified in Stage J; **no new K.1 DB writes**) | Yes | Fresh Stage D pair (`$backupManifestPath`) | Optional: fix app/config defect without DB rollback, OR execute Step 2 + Step 3 to return to Stage D pre-adoption state | **NO** until K.1 passes OR Step 3 Recovery Parity PASS | Stage C baseline, Stage D manifest, `$postLog`, K.1 error logs |
| **Stage K.2 (Write-Producing Auth Smoke Failure)** | **YES** (already migrated **AND** `POST /api/auth/login` or `logout` wrote to `dbo.AuthSessions` / `dbo.LoginAttempts`) | Yes | Fresh Stage D pair (`$backupManifestPath`) | Decision required: diagnose/fix forward, OR execute Step 2 + Step 3 (note: rollback reverts both migration AND Phase K.2 test writes back to Stage D pre-adoption state) | **NO** until resolved OR Step 3 Recovery Parity PASS | Stage C baseline, Stage D manifest, `$postLog`, Phase K.2 test-account/timestamp/write logs |
| **Section 2 Step 2 / Step 3 (Rollback Restore or Parity Failure)** | Yes (possibly `RESTORING`, `SINGLE_USER`, `SUSPECT`, or parity mismatch) | Yes | Fresh Stage D pair (`$backupManifestPath` — retry with `$secondaryBak` if `RESTORING`; escalate to DBA if `SUSPECT`/`RECOVERY_PENDING`) | Yes (retry from `master` or DBA escalate) | **NO** — keep maintenance mode active | Stage C baseline (untouched), Stage D manifest, Step 2/Step 3 failure diagnostics |
| **Section 2 Step 4 (App Restart Failure After Step 3 Recovery Parity PASS)** | Restored & **already verified** at Stage C parity | Yes | Fresh Stage D pair (already restored & verified) | **NO — do NOT trigger an unnecessary second database restore**; troubleshoot application/config/host issue only | **NO** until app startup & smoke checks pass | Original Stage C baseline, Stage D manifest, `RMS_recovery_verification_*.json`/`.txt`, app startup logs |

### Hardened PowerShell Recovery Procedure (Emergency Rollback Only)

This procedure guarantees:
- **Mandatory Stage D backup identity & dual-copy hash enforcement (`Resolve-ApprovedStageDRestoreBackup`):** Before touching `RMS`, loads and strictly validates the current change window's persisted Stage D backup manifest (`$backupManifestPath`, supporting PowerShell session restarts), enforces exact filename pattern `RMS_live_adoption_<YYYYMMDD_HHMMSS>.bak`, explicitly rejects `RMS_pre_live_adoption_20261126_191403.bak` and any unlisted/renamed `.bak`, verifies both approved copies exist with distinct full paths and non-zero manifest sizes, recomputes SHA-256 on **both** the selected copy and the other approved copy against recorded Stage D hashes, verifies `COPY_ONLY`/`CHECKSUM` options and `StorageAttestation`, and rejects stale/malformed/mismatched manifests—with **no override** permitting arbitrary old backups. *(If catastrophic primary-disk failure destroyed `$primaryBak` so only `$secondaryBak` survives, escalate to a DBA under formal incident recovery rather than bypassing dual-copy verification.)*
- **Pre-restore `RESTORE VERIFYONLY WITH CHECKSUM` abort gate:** Re-verifies the selected approved backup (including explicit `is valid` output) **before** altering `RMS`.
- **Pre-restore `sys.databases` state inspection on `master`:** Inspects `state_desc` and `user_access_desc` **before** attempting `SET SINGLE_USER`:
  - `ONLINE|*`: enters `SINGLE_USER WITH ROLLBACK IMMEDIATE`, then executes `RESTORE DATABASE ... WITH REPLACE, RECOVERY, CHECKSUM`.
  - `RESTORING|*`: skips `SET SINGLE_USER` (which cannot succeed on a `RESTORING` database) and executes `RESTORE DATABASE ... WITH REPLACE, RECOVERY, CHECKSUM` directly.
  - Any other or unknown state (`SUSPECT`, `RECOVERY_PENDING`, `OFFLINE`, `EMERGENCY`, missing): **aborts fail-closed** without executing an automated destructive action and escalates to a DBA.
- **Unconditional `finally` database-state inspection on `master`:** Always inspects `sys.databases` for `[RMS]` from `master` (no flag gating), attempts `ALTER DATABASE [RMS] SET MULTI_USER` whenever `ONLINE|SINGLE_USER` or `ONLINE|RESTRICTED_USER`, and verifies final status.
- **Terminating failure on post-restore / `MULTI_USER` errors:** If `RESTORE` succeeded but `SET MULTI_USER` fails, the final state query fails, or `[RMS]` does not end in `ONLINE|MULTI_USER`, the script raises an unmistakable terminating error, keeps maintenance mode active, and prohibits starting `RMS-BACKEND`.

1. **Confirm external maintenance isolation is active** and run the Stage A process/port check to confirm zero `RMS-BACKEND` hosts or RMS workers are running.
2. **Execute the hardened `try` / `catch` / `finally` restore script** (all commands connect to `master`; point `$BackupManifestPath` to Stage D's persisted manifest `$backupManifestPath`, set `$ExpectedChangeWindowRunId` to Stage C's `$runTs`, and point `$BackupPath` to `$primaryBak` or `$secondaryBak`):

```powershell
$ServerInstance = "(localdb)\MSSQLLocalDB"
$DatabaseName   = "RMS"

# REQUIRED: Current change window's Stage D manifest, change-window RunId ($runTs), and selected approved copy ($primaryBak or $secondaryBak).
# On a restarted shell, explicitly set all three variables from the archived Stage C / Stage D records before running.
if ([string]::IsNullOrWhiteSpace($BackupManifestPath) -and -not [string]::IsNullOrWhiteSpace($backupManifestPath)) {
    $BackupManifestPath = $backupManifestPath
}
if ([string]::IsNullOrWhiteSpace($ExpectedChangeWindowRunId) -and -not [string]::IsNullOrWhiteSpace($runTs)) {
    $ExpectedChangeWindowRunId = $runTs
}
if ([string]::IsNullOrWhiteSpace($BackupPath)) {
    $BackupPath = "<REQUIRED: exact approved $primaryBak or $secondaryBak from Stage D manifest>"
}

function Resolve-ApprovedStageDRestoreBackup {
    param(
        [Parameter(Mandatory = $true)][string]$ManifestPath,
        [Parameter(Mandatory = $true)][string]$SelectedBackupPath,
        [Parameter(Mandatory = $true)][string]$ExpectedRunId
    )

    if ([string]::IsNullOrWhiteSpace($ExpectedRunId) -or $ExpectedRunId -match '^<.*>$' -or $ExpectedRunId -notmatch '^\d{8}_\d{6}$') {
        throw "RECOVERY ABORTED (FAIL CLOSED): ExpectedChangeWindowRunId ('$ExpectedRunId') is missing or invalid (expected YYYYMMDD_HHMMSS from Stage C). RMS was NOT modified."
    }
    if ([string]::IsNullOrWhiteSpace($ManifestPath) -or $ManifestPath -match '^<.*>$' -or -not (Test-Path -LiteralPath $ManifestPath -PathType Leaf)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D backup manifest not found at '$ManifestPath'. Cannot prove backup identity. RMS was NOT modified."
    }
    if ([string]::IsNullOrWhiteSpace($SelectedBackupPath) -or $SelectedBackupPath -match '^<.*>$') {
        throw "RECOVERY ABORTED (FAIL CLOSED): Selected `$BackupPath placeholder not replaced ('$SelectedBackupPath'). RMS was NOT modified."
    }
    if (-not [System.IO.Path]::IsPathRooted($SelectedBackupPath)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Selected `$BackupPath ('$SelectedBackupPath') must be a fully qualified path. RMS was NOT modified."
    }

    $utf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
    try {
        $manifest = ([System.IO.File]::ReadAllText($ManifestPath, $utf8Strict)) | ConvertFrom-Json -ErrorAction Stop
    }
    catch {
        throw "RECOVERY ABORTED (FAIL CLOSED): Failed reading or deserializing Stage D backup manifest '$ManifestPath' ($($_.Exception.Message)). RMS was NOT modified."
    }

    if ($manifest.ManifestVersion -ne 'RMS-BAK-v1') {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest version '$($manifest.ManifestVersion)' is not 'RMS-BAK-v1'. RMS was NOT modified."
    }
    if ([string]$manifest.ChangeWindowRunId -ne $ExpectedRunId) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stale or mismatched Stage D manifest ChangeWindowRunId '$($manifest.ChangeWindowRunId)' (expected '$ExpectedRunId'). RMS was NOT modified."
    }
    if ([string]$manifest.ServerInstance -ine '(localdb)\MSSQLLocalDB' -or [string]$manifest.DatabaseName -cne 'RMS') {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest target ($($manifest.ServerInstance) / $($manifest.DatabaseName)) does not match (localdb)\MSSQLLocalDB / RMS. RMS was NOT modified."
    }
    $bakTsVal = [string]$manifest.BackupTimestamp
    if ($bakTsVal -notmatch '^\d{8}_\d{6}$') {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest BackupTimestamp '$bakTsVal' is malformed. RMS was NOT modified."
    }
    $createdDt = [datetime]::MinValue
    if (-not [datetime]::TryParse([string]$manifest.CreatedUtc, [System.Globalization.CultureInfo]::InvariantCulture, [System.Globalization.DateTimeStyles]::RoundtripKind, [ref]$createdDt)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest CreatedUtc '$($manifest.CreatedUtc)' is malformed. RMS was NOT modified."
    }
    $opts = @($manifest.BackupOptions)
    if (-not ($opts -contains 'COPY_ONLY') -or -not ($opts -contains 'CHECKSUM')) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest BackupOptions must include both COPY_ONLY and CHECKSUM. RMS was NOT modified."
    }
    if ([string]::IsNullOrWhiteSpace([string]$manifest.StorageAttestation)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest is missing required StorageAttestation. RMS was NOT modified."
    }
    if ($null -eq $manifest.PrimaryBackup -or $null -eq $manifest.SecondaryBackup) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest is missing PrimaryBackup or SecondaryBackup record. RMS was NOT modified."
    }

    $pRaw = [string]$manifest.PrimaryBackup.FullPath
    $sRaw = [string]$manifest.SecondaryBackup.FullPath
    if ([string]::IsNullOrWhiteSpace($pRaw) -or [string]::IsNullOrWhiteSpace($sRaw) -or
        -not [System.IO.Path]::IsPathRooted($pRaw) -or -not [System.IO.Path]::IsPathRooted($sRaw)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest primary/secondary backup paths must be fully qualified. RMS was NOT modified."
    }

    $normPrimary   = [System.IO.Path]::GetFullPath($pRaw)
    $normSecondary = [System.IO.Path]::GetFullPath($sRaw)
    $normSelected  = [System.IO.Path]::GetFullPath($SelectedBackupPath)

    if ($normPrimary.Equals($normSecondary, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest primary and secondary paths are identical ('$normPrimary'). RMS was NOT modified."
    }

    $historicalBannedName = 'RMS_pre_live_adoption_20261126_191403.bak'
    $expectedFileName     = "RMS_live_adoption_$bakTsVal.bak"
    $liveNameRegex        = '^RMS_live_adoption_\d{8}_\d{6}\.bak$'

    foreach ($checkPath in @($normPrimary, $normSecondary, $normSelected)) {
        $leaf = [System.IO.Path]::GetFileName($checkPath)
        if ($leaf -ieq $historicalBannedName) {
            throw "RECOVERY ABORTED (FAIL CLOSED): Historical Phase 3 test backup '$historicalBannedName' is strictly prohibited for live recovery. RMS was NOT modified."
        }
        if ($leaf -notmatch $liveNameRegex -or -not $leaf.Equals($expectedFileName, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "RECOVERY ABORTED (FAIL CLOSED): Backup filename '$leaf' does not match approved Stage D filename '$expectedFileName'. RMS was NOT modified."
        }
    }

    $isPrimary   = $normSelected.Equals($normPrimary, [System.StringComparison]::OrdinalIgnoreCase)
    $isSecondary = $normSelected.Equals($normSecondary, [System.StringComparison]::OrdinalIgnoreCase)
    if (-not $isPrimary -and -not $isSecondary) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Selected backup '$normSelected' is not in the approved Stage D backup pair ('$normPrimary', '$normSecondary'). RMS was NOT modified."
    }

    $recHashPrimary   = ([string]$manifest.PrimaryBackup.Sha256).ToUpperInvariant()
    $recHashSecondary = ([string]$manifest.SecondaryBackup.Sha256).ToUpperInvariant()
    if ($recHashPrimary -notmatch '^[0-9A-F]{64}$' -or $recHashSecondary -notmatch '^[0-9A-F]{64}$' -or $recHashPrimary -ne $recHashSecondary) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Stage D manifest recorded SHA-256 hashes are invalid or mismatched (primary='$recHashPrimary', secondary='$recHashSecondary'). RMS was NOT modified."
    }

    foreach ($entry in @(
        @{ Label = 'PrimaryBackup';   Path = $normPrimary;   ExpectedLen = [int64]$manifest.PrimaryBackup.LengthBytes;   ExpectedHash = $recHashPrimary },
        @{ Label = 'SecondaryBackup'; Path = $normSecondary; ExpectedLen = [int64]$manifest.SecondaryBackup.LengthBytes; ExpectedHash = $recHashSecondary }
    )) {
        if (-not (Test-Path -LiteralPath $entry.Path -PathType Leaf)) {
            throw "RECOVERY ABORTED (FAIL CLOSED): Approved $($entry.Label) file is missing at '$($entry.Path)'. RMS was NOT modified."
        }
        $item = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
        if ($item.Length -le 0 -or $entry.ExpectedLen -le 0 -or $item.Length -ne $entry.ExpectedLen) {
            throw "RECOVERY ABORTED (FAIL CLOSED): Approved $($entry.Label) size mismatch at '$($entry.Path)' (actual=$($item.Length), manifest=$($entry.ExpectedLen)). RMS was NOT modified."
        }
        $liveHash = (Get-FileHash -LiteralPath $entry.Path -Algorithm SHA256 -ErrorAction Stop).Hash.ToUpperInvariant()
        if ($liveHash -ne $entry.ExpectedHash) {
            throw "RECOVERY ABORTED (FAIL CLOSED): Live SHA-256 mismatch on $($entry.Label) '$($entry.Path)' (actual=$liveHash, manifest=$($entry.ExpectedHash)). RMS was NOT modified."
        }
    }

    return [PSCustomObject]@{
        SelectedPath       = $normSelected
        SelectedRole       = if ($isPrimary) { 'Primary' } else { 'Secondary' }
        OtherApprovedPath  = if ($isPrimary) { $normSecondary } else { $normPrimary }
        VerifiedSha256     = $recHashPrimary
        ChangeWindowRunId  = $ExpectedRunId
        BackupTimestamp    = $bakTsVal
        StorageAttestation = [string]$manifest.StorageAttestation
    }
}

# 1. Pre-flight abort gate: enforce Stage D backup identity, dual-copy SHA-256 integrity, and RESTORE VERIFYONLY WITH CHECKSUM BEFORE touching RMS
$approvedBackup = Resolve-ApprovedStageDRestoreBackup -ManifestPath $BackupManifestPath -SelectedBackupPath $BackupPath -ExpectedRunId $ExpectedChangeWindowRunId
$BackupPath     = $approvedBackup.SelectedPath
$sqlBackupPath  = $BackupPath.Replace("'", "''")
Write-Host "[1/5] Approved Stage D $($approvedBackup.SelectedRole) backup identity & dual-copy SHA-256 verified ($($approvedBackup.VerifiedSha256)). Running RESTORE VERIFYONLY WITH CHECKSUM..."
$verifyOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$sqlBackupPath' WITH CHECKSUM;" 2>&1
$verifyExit = $LASTEXITCODE
$verifyOut | ForEach-Object { Write-Host $_ }
if ($verifyExit -ne 0) {
    Write-Error "RECOVERY ABORTED: RESTORE VERIFYONLY WITH CHECKSUM failed (exit code $verifyExit). [$DatabaseName] was NOT altered."
    throw "Backup verification failed. Retry using the second independent off-project backup copy ($($approvedBackup.OtherApprovedPath))."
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

#### Step 2b — Relocation Restore Fallback (`RESTORE FILELISTONLY` + `WITH MOVE`, ONLY When Original MDF/LDF Paths Are Unavailable)

Use this fallback **only** if Step 2's in-place restore cannot write to the original LocalDB data/log file path (e.g., original directory/volume failure). **Never manually delete or overwrite existing database files.** Prefer an operator-approved **local NTFS destination** accessible to LocalDB's interactive Windows user context (do not invent a destination path).

> **SECURITY CONTEXT & ACCESS DISTINCTION (CRITICAL — DO NOT CONFLATE):**
> 1. **PowerShell directory probe (`File.WriteAllText` + delete):** Confirms **only** that the current PowerShell security token can create and remove a temporary file in `$RelocationDir`. It does **NOT** prove that the SQL Server / LocalDB process can create database files at the destination.
> 2. **ACL and path inspection:** Confirms the intended fully qualified path, local NTFS volume, free space, absence of reparse points/junctions/mapped-drive dependencies, and expected NTFS ACLs for the LocalDB interactive Windows user as **supporting pre-check evidence only**.
> 3. **Backup read access (`RESTORE VERIFYONLY WITH CHECKSUM`):** Confirms **only** that SQL Server / LocalDB can read and checksum-verify the selected Stage D `.bak` file — **not** write permission for the destination MDF/LDF files, and does **not** predict relocation success.
> 4. **Actual database-file destination access (definitive runtime proof):** The successful execution of `RESTORE DATABASE [RMS] ... WITH MOVE` is the **sole definitive runtime proof** that SQL Server / LocalDB can create and write every relocated database file.

**Mandatory Destination Prerequisites (Verify & Record BEFORE Entering Destructive Restore):**
- Exact fully qualified operator-approved local NTFS relocation directory (`$RelocationDir`).
- LocalDB execution/security context (interactive Windows user owning `(localdb)\MSSQLLocalDB`).
- NTFS ACL inspection confirming expected modify/write permissions for that user (supporting evidence only).
- Available free space on the destination volume adequate for the summed byte size of all logical files reported by `RESTORE FILELISTONLY`.
- Local fixed NTFS volume only — **no** mapped-drive-only dependency (`DriveType = Network` / UNC-only rejected).
- **No** reparse point, directory junction, symbolic link, or mount-point ambiguity along `$RelocationDir`.
- **No** existing target files and **no** `sys.master_files` collision with any attached database on the instance.
- Unique planned destination path for **every** logical file returned by `RESTORE FILELISTONLY`.

This fallback enforces the exact same H1 Stage D backup identity/hash gate (`Resolve-ApprovedStageDRestoreBackup`), inspects the relocation path and PowerShell probe (clearly labeled as non-LocalDB supporting checks), checks `RESTORE VERIFYONLY WITH CHECKSUM`, discovers **every** logical file and required byte size via `RESTORE FILELISTONLY`, checks free disk space and `sys.master_files` collisions across **all** databases, builds explicit `MOVE` clauses for every logical file, and preserves identical `ONLINE`/`RESTORING` and `finally` `MULTI_USER` fail-closed behavior:

```powershell
$ServerInstance = "(localdb)\MSSQLLocalDB"
$DatabaseName   = "RMS"
# Operator-configured local NTFS relocation directory (must exist, be local fixed NTFS without reparse points, and not collide with attached DB files)
$RelocationDir  = "<REQUIRED_OPERATOR_APPROVED_LOCAL_NTFS_RELOCATION_DIR>"

if ([string]::IsNullOrWhiteSpace($RelocationDir) -or $RelocationDir -match '^<.*>$' -or -not (Test-Path -LiteralPath $RelocationDir -PathType Container)) {
    throw "RECOVERY ABORTED (FAIL CLOSED): Configure `$RelocationDir with an existing, operator-approved local NTFS directory before running relocation restore. RMS was NOT modified."
}
if ($RelocationDir.StartsWith('\\') -or -not [System.IO.Path]::IsPathRooted($RelocationDir) -or $RelocationDir -notmatch '^[A-Za-z]:\\') {
    throw "RECOVERY ABORTED (FAIL CLOSED): Relocation directory '$RelocationDir' must be a fully qualified local NTFS path (no UNC or mapped-drive-only dependency). RMS was NOT modified."
}
$normRelocDir = [System.IO.Path]::GetFullPath($RelocationDir).TrimEnd('\')
$relocRoot    = [System.IO.Path]::GetPathRoot($normRelocDir)
$relocDrive   = New-Object System.IO.DriveInfo($relocRoot)
if (-not $relocDrive.IsReady -or $relocDrive.DriveType -ne [System.IO.DriveType]::Fixed -or $relocDrive.DriveFormat -ine 'NTFS') {
    throw "RECOVERY ABORTED (FAIL CLOSED): Relocation volume '$relocRoot' must be a ready, local Fixed NTFS volume (observed DriveType=$($relocDrive.DriveType), Format=$($relocDrive.DriveFormat)). RMS was NOT modified."
}

# Reject reparse points, directory junctions, symbolic links, or mount points along $normRelocDir
$walkPath = $normRelocDir
while (-not [string]::IsNullOrWhiteSpace($walkPath) -and -not $walkPath.Equals($relocRoot.TrimEnd('\'), [System.StringComparison]::OrdinalIgnoreCase)) {
    $di = [System.IO.DirectoryInfo]::new($walkPath)
    if (($di.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Reparse point / junction / mount point detected at '$walkPath'. Use a direct local NTFS path. RMS was NOT modified."
    }
    $nextPath = Split-Path -Path $walkPath -Parent
    if ([string]::IsNullOrWhiteSpace($nextPath) -or $nextPath -eq $walkPath) { break }
    $walkPath = $nextPath
}

# Supporting check ONLY: inspect current Windows user, ACL summary, and PowerShell-token temp-file probe (NOT proof of LocalDB write permission)
$currentPsUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
Write-Host "Supporting pre-check (NOT proof of LocalDB write access): Current PowerShell user='$currentPsUser', RelocationDir='$normRelocDir', Volume='$relocRoot' ($($relocDrive.DriveFormat), FreeBytes=$($relocDrive.AvailableFreeSpace))."
try {
    $aclSummary = (Get-Acl -LiteralPath $normRelocDir -ErrorAction Stop).Access |
        Select-Object IdentityReference, FileSystemRights, AccessControlType
    Write-Host "Supporting pre-check NTFS ACLs on '$normRelocDir' (verify LocalDB interactive user context):"
    $aclSummary | Format-Table -AutoSize | Out-String | ForEach-Object { Write-Host $_ }
}
catch {
    throw "RECOVERY ABORTED (FAIL CLOSED): Failed inspecting NTFS ACLs on '$normRelocDir' ($($_.Exception.Message)). RMS was NOT modified."
}
$writeProbe = Join-Path $normRelocDir ("rms_ps_token_probe_" + [guid]::NewGuid().ToString('N') + ".tmp")
try {
    [System.IO.File]::WriteAllText($writeProbe, "ps-token-probe", (New-Object System.Text.UTF8Encoding($false, $true)))
    Remove-Item -LiteralPath $writeProbe -Force -ErrorAction Stop
    Write-Host "Supporting check PASS: Current PowerShell token created and removed probe file in '$normRelocDir' (does NOT prove LocalDB process write permission; RESTORE WITH MOVE is the definitive runtime proof)."
}
catch {
    throw "RECOVERY ABORTED (FAIL CLOSED): PowerShell token could not create/remove temporary probe file in '$normRelocDir' ($($_.Exception.Message)). RMS was NOT modified."
}

# 1. Enforce exact Stage D backup identity & dual-copy SHA-256 check (reuses Resolve-ApprovedStageDRestoreBackup from Step 2)
if ($null -eq (Get-Command -Name 'Resolve-ApprovedStageDRestoreBackup' -CommandType Function -ErrorAction SilentlyContinue)) {
    throw "RECOVERY ABORTED (FAIL CLOSED): Resolve-ApprovedStageDRestoreBackup is not loaded. Load Step 2 helper definitions first."
}
$approvedBackup = Resolve-ApprovedStageDRestoreBackup -ManifestPath $BackupManifestPath -SelectedBackupPath $BackupPath -ExpectedRunId $ExpectedChangeWindowRunId
$BackupPath     = $approvedBackup.SelectedPath
$sqlBackupPath  = $BackupPath.Replace("'", "''")

# 2. Re-verify backup read access & CHECKSUM integrity (confirms backup readability ONLY, NOT destination write permission)
$verOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE VERIFYONLY FROM DISK = N'$sqlBackupPath' WITH CHECKSUM;" 2>&1
$verExit = $LASTEXITCODE
$verOut | ForEach-Object { Write-Host $_ }
if ($verExit -ne 0 -or (($verOut | ForEach-Object { $_.ToString() }) -join "`n") -notmatch '(?i)is valid') {
    throw "RECOVERY ABORTED (FAIL CLOSED): RESTORE VERIFYONLY WITH CHECKSUM failed for '$BackupPath' (exit code $verExit). RMS was NOT altered."
}

# 3. Discover EVERY logical file and required byte size in the backup via RESTORE FILELISTONLY (do not assume only 1 MDF + 1 LDF)
$logicalFiles = @()
$flConn = New-Object System.Data.SqlClient.SqlConnection("Server=$ServerInstance;Database=master;Integrated Security=True;Pooling=false;")
try {
    $flConn.Open()
    $flCmd = $flConn.CreateCommand()
    try {
        $flCmd.CommandText = "RESTORE FILELISTONLY FROM DISK = N'$sqlBackupPath';"
        $flReader = $flCmd.ExecuteReader()
        try {
            while ($flReader.Read()) {
                $logicalFiles += [PSCustomObject]@{
                    LogicalName  = [string]$flReader['LogicalName']
                    PhysicalName = [string]$flReader['PhysicalName']
                    Type         = [string]$flReader['Type']
                    FileId       = [int64]$flReader['FileId']
                    SizeBytes    = [int64]$flReader['Size']
                }
            }
        }
        finally { $flReader.Dispose() }
    }
    finally { $flCmd.Dispose() }
}
finally {
    if ($flConn.State -ne 'Closed') { $flConn.Close() }
    $flConn.Dispose()
}

if ($logicalFiles.Count -eq 0 -or -not ($logicalFiles | Where-Object { $_.Type -ieq 'D' }) -or -not ($logicalFiles | Where-Object { $_.Type -ieq 'L' })) {
    throw "RECOVERY ABORTED (FAIL CLOSED): RESTORE FILELISTONLY did not return required data (D) and log (L) files."
}

$totalRequiredBytes = [int64]0
foreach ($lf in $logicalFiles) { $totalRequiredBytes += $lf.SizeBytes }
$freeBytes = (New-Object System.IO.DriveInfo($relocRoot)).AvailableFreeSpace
if ($totalRequiredBytes -le 0 -or $freeBytes -lt $totalRequiredBytes) {
    throw "RECOVERY ABORTED (FAIL CLOSED): Insufficient free space on '$relocRoot' (available=$freeBytes bytes, backup logical files require=$totalRequiredBytes bytes). RMS was NOT altered."
}
Write-Host "Supporting pre-check: Backup requires $totalRequiredBytes bytes across $($logicalFiles.Count) logical file(s); '$relocRoot' has $freeBytes bytes free."

# 4. Query sys.master_files across ALL databases on master to reject ANY path collision with attached databases
$attachedOut  = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT physical_name FROM sys.master_files;" 2>&1
$attachedExit = $LASTEXITCODE
if ($attachedExit -ne 0) {
    $attachedOut | ForEach-Object { Write-Host $_ }
    throw "RECOVERY ABORTED (FAIL CLOSED): Failed querying sys.master_files for collision check (exit code $attachedExit)."
}
$attachedPaths = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($ap in @($attachedOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })) {
    [void]$attachedPaths.Add([System.IO.Path]::GetFullPath(($ap -replace '^\\\\\?\\(?=[A-Za-z]:\\)', '')))
}

$relocTs     = Get-Date -Format 'yyyyMMdd_HHmmss'
$moveClauses = @()
$plannedSet  = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($lf in ($logicalFiles | Sort-Object FileId)) {
    $origExt = [System.IO.Path]::GetExtension($lf.PhysicalName)
    if ([string]::IsNullOrWhiteSpace($origExt)) {
        $origExt = if ($lf.Type -ieq 'L') { '.ldf' } elseif ($lf.FileId -eq 1) { '.mdf' } else { '.ndf' }
    }
    $safeLogical = ($lf.LogicalName -replace '[^A-Za-z0-9_.-]', '_')
    $targetFile  = [System.IO.Path]::GetFullPath((Join-Path $normRelocDir "${safeLogical}_reloc_${relocTs}_f$($lf.FileId)$origExt"))
    if (-not $plannedSet.Add($targetFile)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Duplicate planned relocation path '$targetFile'."
    }
    if ($attachedPaths.Contains($targetFile) -or (Test-Path -LiteralPath $targetFile)) {
        throw "RECOVERY ABORTED (FAIL CLOSED): Planned relocation file '$targetFile' already exists or collides with an attached database file in sys.master_files."
    }
    $sqlLogName = $lf.LogicalName.Replace("'", "''")
    $sqlTgtPath = $targetFile.Replace("'", "''")
    $moveClauses += "MOVE N'$sqlLogName' TO N'$sqlTgtPath'"
}
$moveSql = $moveClauses -join ", "
Write-Host "Planned WITH MOVE clauses: $moveSql"

# 5. Inspect pre-restore state on master, execute relocated RESTORE WITH MOVE (definitive runtime proof of LocalDB destination access), and enforce unconditional finally MULTI_USER verification
$preStateOut  = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
$preStateExit = $LASTEXITCODE
if ($preStateExit -ne 0) {
    $preStateOut | ForEach-Object { Write-Host $_ }
    throw "RECOVERY ABORTED (FAIL CLOSED): Failed to query pre-restore sys.databases state (exit code $preStateExit)."
}
$preDbState = ($preStateOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
if ($preDbState -notmatch '^(ONLINE|RESTORING)\|') {
    throw "RECOVERY ABORTED (FAIL CLOSED): [$DatabaseName] is in state '$preDbState' (neither ONLINE nor RESTORING). Keep maintenance mode ENABLED and escalate to DBA."
}

$relocRestoreOk   = $false
$relocFinallyFail = $null
try {
    if ($preDbState -like "ONLINE|*") {
        $suOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;" 2>&1
        $suExit = $LASTEXITCODE
        if ($suExit -ne 0) { $suOut | ForEach-Object { Write-Host $_ }; throw "Failed setting SINGLE_USER (exit code $suExit)." }
    }
    $restOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "RESTORE DATABASE [$DatabaseName] FROM DISK = N'$sqlBackupPath' WITH REPLACE, RECOVERY, CHECKSUM, STATS = 10, $moveSql;" 2>&1
    $restExit = $LASTEXITCODE
    $restOut | ForEach-Object { Write-Host $_ }
    if ($restExit -ne 0) { throw "Relocated RESTORE DATABASE WITH MOVE failed (exit code $restExit). Keep external ingress isolation ENABLED, do NOT start RMS-BACKEND, preserve exact error/exit code, inspect sys.databases from master, do NOT delete MDF/LDF files manually, and do NOT blindly retry with the same target paths." }
    $relocRestoreOk = $true
}
finally {
    $stOut  = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $stExit = $LASTEXITCODE
    if ($stExit -ne 0) {
        $relocFinallyFail = "Failed querying [$DatabaseName] state in finally (exit code $stExit)."
    }
    else {
        $obs = ($stOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
        if ($obs -in @('ONLINE|SINGLE_USER', 'ONLINE|RESTRICTED_USER')) {
            $muOut  = sqlcmd -S $ServerInstance -d master -E -b -Q "ALTER DATABASE [$DatabaseName] SET MULTI_USER;" 2>&1
            $muExit = $LASTEXITCODE
            if ($muExit -ne 0) { $muOut | ForEach-Object { Write-Host $_ }; $relocFinallyFail = "Failed returning [$DatabaseName] to MULTI_USER (exit code $muExit)." }
        }
    }
    $finOut  = sqlcmd -S $ServerInstance -d master -E -b -h -1 -W -Q "SET NOCOUNT ON; SELECT state_desc + '|' + user_access_desc + '|' + CAST(is_read_only AS nvarchar(1)) FROM sys.databases WHERE name = N'$DatabaseName';" 2>&1
    $finExit = $LASTEXITCODE
    $finOut | ForEach-Object { Write-Host $_ }
    $finState = ($finOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' } | Select-Object -First 1)
    if ($finExit -ne 0 -or $finState -ne 'ONLINE|MULTI_USER|0') {
        if ($null -eq $relocFinallyFail) { $relocFinallyFail = "Final relocated database state is '$finState' (exit $finExit; expected ONLINE|MULTI_USER|0)." }
        Write-Error "[finally] CRITICAL: $relocFinallyFail Keep external ingress isolation ENABLED and do NOT start RMS-BACKEND."
    }
    if ($relocRestoreOk -and $null -ne $relocFinallyFail) {
        throw "RELOCATION RECOVERY FAILED: $relocFinallyFail Keep external ingress isolation ENABLED and do NOT start RMS-BACKEND."
    }
}
```

**Mandatory Failure Behavior if `RESTORE DATABASE ... WITH MOVE` Fails:**
- Keep external ingress isolation **enabled** and do **not** start `RMS-BACKEND`.
- Preserve the exact SQL Server error text and `sqlcmd` exit code in the change record.
- Inspect `RMS` database state from `master` (`sys.databases`), rely on the `finally` `ONLINE|MULTI_USER|0` verification, and escalate to DBA if the database is not safely `ONLINE` and `MULTI_USER`.
- Do **not** blindly retry with the same target paths, and do **not** manually delete any MDF/LDF files.
- If switching to the approved secondary Stage D backup copy, invoke it **only** through the exact same H1 `Resolve-ApprovedStageDRestoreBackup` manifest/hash guard.
- Never claim that a successful PowerShell probe or `RESTORE VERIFYONLY` predicts relocation restore success.

3. **Verify the restored `RMS` database against the ORIGINAL Stage C baseline (Dedicated Recovery Parity Verification):**
   - Confirm Step 2's final output reported `ONLINE|MULTI_USER|0`.
   - **PROHIBITED:** Do **not** re-run the full Stage C baseline-creation script—re-running Stage C would create a new baseline and overwrite `$preState`, `$preLog`, and `$preStatePath`.
   - Execute the dedicated recovery parity verification block below. It loads and strictly validates the **original** Stage C JSON baseline (including `Meta`, all 6 `Metrics`, all 9 tables / 57 columns, sequences, and `Statuses` identity) into a preserved read-only variable binding (`$originalPreState`, bound with `-Option ReadOnly` to prevent reassignment, whose nested structures the procedure never mutates; `$preState`, `$preLog`, and `$preStatePath` are never assigned or overwritten), reloads only the Stage C `RMS-FP-v2` helper definitions if the PowerShell session restarted (without running Stage C's snapshot or evidence writes), captures the restored state into a separate `$restoredState` variable, verifies every restored metric against **both** `$originalPreState.Metrics` and the fixed pre-adoption invariants, verifies all 9 tables / 57 columns (`RowCount`, `FormatVersion`, `ColumnCount`, `Sha256`, `SchemaSha256`), both sequences, and `Statuses` identity against `$originalPreState`, and persists a separate readback-verified recovery evidence pair (`RMS_recovery_verification_<timestamp>.json` and `.txt`):

```powershell
# Dedicated Recovery Parity Verification (NEVER re-runs Stage C and NEVER overwrites $preState, $preLog, or $preStatePath)
$expectedRepoRoot = [System.IO.Path]::GetFullPath("C:\Users\basil\Downloads\RMS\RMS").TrimEnd('\')
$currentDir       = [System.IO.Path]::GetFullPath((Get-Location).Path).TrimEnd('\')
if (-not $currentDir.Equals($expectedRepoRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
    -not (Test-Path -LiteralPath (Join-Path $currentDir '.git'))) {
    throw "ABORT (FAIL CLOSED): Recovery verification must run from the RMS Git repository root '$expectedRepoRoot' (current directory: '$currentDir')."
}
$outputsDir = Join-Path $expectedRepoRoot 'outputs'
if (-not (Test-Path -LiteralPath $outputsDir -PathType Container)) {
    throw "ABORT (FAIL CLOSED): Expected outputs directory '$outputsDir' does not exist."
}

# 1. Identify ORIGINAL Stage C baseline paths (if the shell restarted, set $originalPreStatePath explicitly before running)
if ([string]::IsNullOrWhiteSpace($originalPreStatePath)) {
    if (-not [string]::IsNullOrWhiteSpace($preStatePath)) {
        $originalPreStatePath = $preStatePath
    }
    else {
        throw "ABORT (FAIL CLOSED): Set `$originalPreStatePath to the ORIGINAL Stage C JSON baseline (outputs\RMS_pre_adoption_state_<original_runTs>.json) before running recovery verification."
    }
}
if ($originalPreStatePath -match '^<.*>$' -or -not (Test-Path -LiteralPath $originalPreStatePath -PathType Leaf)) {
    throw "ABORT (FAIL CLOSED): Original Stage C JSON baseline file not found at '$originalPreStatePath'. Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
}
$originalPreLogPath = if (-not [string]::IsNullOrWhiteSpace($preLog)) {
    $preLog
}
else {
    [System.IO.Path]::ChangeExtension($originalPreStatePath, '.txt')
}

# 2. Ensure Stage C RMS-FP-v2 helper definitions are loaded (on restarted session, load helper definitions ONLY without running Stage C snapshot/writes)
if ($null -eq (Get-Command -Name 'Get-RmsAllTableFingerprints' -CommandType Function -ErrorAction SilentlyContinue) -or
    $null -eq (Get-Command -Name 'Save-VerifiedEvidenceFile' -CommandType Function -ErrorAction SilentlyContinue) -or
    $script:RmsFingerprintVersion -ne 'RMS-FP-v2' -or
    $null -eq $script:RmsExpectedTableColumns) {
    $runbookFile = Join-Path $expectedRepoRoot 'RMS-BACKEND\Database\LIVE_ADOPTION_RUNBOOK.md'
    if (-not (Test-Path -LiteralPath $runbookFile -PathType Leaf)) {
        throw "ABORT (FAIL CLOSED): Cannot locate '$runbookFile' to reload Stage C RMS-FP-v2 helper definitions."
    }
    $utf8StrictLoad = New-Object System.Text.UTF8Encoding($false, $true)
    $rbContent      = [System.IO.File]::ReadAllText($runbookFile, $utf8StrictLoad)
    $rbBlocks       = [regex]::Matches($rbContent, '(?ms)^```powershell\r?\n(.*?)\r?\n```')
    $matchedBlocks  = @()
    foreach ($blk in $rbBlocks) {
        $bText = $blk.Groups[1].Value
        if ($bText -match '(?m)^\$script:RmsFingerprintVersion\s*=\s*''RMS-FP-v2''\s*$' -and $bText -match '(?m)^function\s+Save-VerifiedEvidenceFile\b') {
            $matchedBlocks += $bText
        }
    }
    if ($matchedBlocks.Count -ne 1) {
        throw "ABORT (FAIL CLOSED): Expected exactly 1 Stage C RMS-FP-v2 helper block in '$runbookFile', found $($matchedBlocks.Count)."
    }
    $stageCBlockText = $matchedBlocks[0]
    $startMatches    = [regex]::Matches($stageCBlockText, '(?m)^\$script:RmsFingerprintVersion\s*=\s*''RMS-FP-v2''\s*$')
    $endMatches      = [regex]::Matches($stageCBlockText, '(?m)^\$runTs\s*=\s*Get-Date\b')
    if ($startMatches.Count -ne 1 -or $endMatches.Count -ne 1) {
        throw "ABORT (FAIL CLOSED): Expected exactly 1 Stage C helper start marker (found $($startMatches.Count)) and 1 `$runTs = Get-Date end marker (found $($endMatches.Count)) in '$runbookFile'."
    }
    $sIdx = $startMatches[0].Index
    $eIdx = $endMatches[0].Index
    if ($eIdx -le $sIdx) {
        throw "ABORT (FAIL CLOSED): Stage C helper slice markers are out of order (start=$sIdx, end=$eIdx) in '$runbookFile'."
    }
    $stageCHelpers = $stageCBlockText.Substring($sIdx, $eIdx - $sIdx)
    if ([string]::IsNullOrWhiteSpace($stageCHelpers)) {
        throw "ABORT (FAIL CLOSED): Failed to isolate Stage C RMS-FP-v2 helper definitions from '$runbookFile'."
    }
    if ($stageCHelpers -match '\bsqlcmd\b' -or $stageCHelpers -match 'Save-VerifiedEvidenceFile\s+-DestinationPath') {
        throw "ABORT (FAIL CLOSED): Extracted Stage C helper slice unexpectedly contained execution statements; refusing to evaluate."
    }
    $parseTokens = $null
    $parseErrors = $null
    [void][System.Management.Automation.Language.Parser]::ParseInput($stageCHelpers, [ref]$parseTokens, [ref]$parseErrors)
    if ($parseErrors.Count -gt 0) {
        throw "ABORT (FAIL CLOSED): Extracted Stage C helper definitions had $($parseErrors.Count) PowerShell parse error(s)."
    }
    Invoke-Expression $stageCHelpers
}
if ($null -eq (Get-Command -Name 'Get-RmsAllTableFingerprints' -CommandType Function -ErrorAction SilentlyContinue) -or
    $null -eq (Get-Command -Name 'Save-VerifiedEvidenceFile' -CommandType Function -ErrorAction SilentlyContinue) -or
    $script:RmsFingerprintVersion -ne 'RMS-FP-v2' -or
    $null -eq $script:RmsExpectedTableColumns) {
    throw "ABORT (FAIL CLOSED): Stage C RMS-FP-v2 helper functions are unavailable after reload check."
}

# 3. Load and strictly validate ORIGINAL Stage C baseline into preserved read-only binding $originalPreState
$expectedPreAdoptionMetrics = [ordered]@{
    UserTables                = 9
    DisabledOrUntrustedChecks = 0
    DisabledTriggers          = 0
    TotalChecks               = 13
    TotalTriggers             = 5
    ConvergedEmpIndexes       = 0
}

$recUtf8Strict = New-Object System.Text.UTF8Encoding($false, $true)
try {
    $origRaw  = [System.IO.File]::ReadAllText($originalPreStatePath, $recUtf8Strict)
    $origJson = $origRaw | ConvertFrom-Json -ErrorAction Stop
}
catch {
    throw "ABORT (FAIL CLOSED): Failed reading or deserializing original baseline '$originalPreStatePath' ($($_.Exception.Message)). Keep maintenance mode ENABLED."
}

if ($origJson.FingerprintVersion -ne 'RMS-FP-v2') {
    throw "ABORT (FAIL CLOSED): Original baseline FingerprintVersion '$($origJson.FingerprintVersion)' is not 'RMS-FP-v2'. Refusing recovery parity verification against non-v2 baseline."
}
if ($null -eq $origJson.Meta -or $null -eq $origJson.Metrics -or $null -eq $origJson.Tables -or $null -eq $origJson.Sequences -or $null -eq $origJson.Ident) {
    throw "ABORT (FAIL CLOSED): Original baseline '$originalPreStatePath' is missing required top-level section(s)."
}

$origParsed = [ordered]@{
    FingerprintVersion = [string]$origJson.FingerprintVersion
    Meta               = [ordered]@{}
    Metrics            = [ordered]@{}
    Tables             = [ordered]@{}
    Sequences          = [ordered]@{}
    Ident              = [ordered]@{}
}

# 3a. Explicitly validate ORIGINAL baseline Meta section
$origMetaProps = @($origJson.Meta.PSObject.Properties)
foreach ($mp in $origMetaProps) {
    if ($null -eq $mp.Value -or -not ($mp.Value -is [string])) {
        throw "ABORT (FAIL CLOSED): Original baseline Meta.$($mp.Name) is null or non-string."
    }
    $origParsed.Meta[$mp.Name] = [string]$mp.Value
}
if (-not $origParsed.Meta.Contains('CapturedUtc') -or [string]::IsNullOrWhiteSpace($origParsed.Meta['CapturedUtc'])) {
    throw "ABORT (FAIL CLOSED): Original baseline Meta.CapturedUtc is missing or empty."
}
if (-not $origParsed.Meta.Contains('DatabaseState') -or $origParsed.Meta['DatabaseState'] -ne 'ONLINE') {
    throw "ABORT (FAIL CLOSED): Original baseline Meta.DatabaseState must equal 'ONLINE' (got '$($origParsed.Meta['DatabaseState'])')."
}
if (-not $origParsed.Meta.Contains('UserAccess') -or $origParsed.Meta['UserAccess'] -ne 'MULTI_USER') {
    throw "ABORT (FAIL CLOSED): Original baseline Meta.UserAccess must equal 'MULTI_USER' (got '$($origParsed.Meta['UserAccess'])')."
}
if (-not $origParsed.Meta.Contains('EFHistory') -or $origParsed.Meta['EFHistory'] -ne 'NULL') {
    throw "ABORT (FAIL CLOSED): Original baseline Meta.EFHistory must equal 'NULL' (got '$($origParsed.Meta['EFHistory'])')."
}

# 3b. Explicitly validate ORIGINAL baseline Metrics section (exact 6 keys and Stage C pre-adoption invariants)
$origMetricProps = @($origJson.Metrics.PSObject.Properties)
if ($origMetricProps.Count -ne $expectedPreAdoptionMetrics.Count) {
    throw "ABORT (FAIL CLOSED): Original baseline Metrics key count ($($origMetricProps.Count)) does not match expected $($expectedPreAdoptionMetrics.Count)."
}
foreach ($mp in $origMetricProps) {
    $mName = $mp.Name
    $mVal  = $mp.Value
    if (-not $expectedPreAdoptionMetrics.Contains($mName)) {
        throw "ABORT (FAIL CLOSED): Original baseline contains unexpected metric key '$mName'."
    }
    if ($null -eq $mVal -or -not ($mVal -is [int] -or $mVal -is [long])) {
        throw "ABORT (FAIL CLOSED): Original baseline metric '$mName' has non-integer or malformed value '$mVal'."
    }
    $mInt = [int]$mVal
    if ($mInt -ne $expectedPreAdoptionMetrics[$mName]) {
        throw "ABORT (FAIL CLOSED): Original baseline metric '$mName' value ($mInt) violates accepted Stage C pre-adoption invariant ($($expectedPreAdoptionMetrics[$mName]))."
    }
    $origParsed.Metrics[$mName] = $mInt
}
foreach ($reqMetric in $expectedPreAdoptionMetrics.Keys) {
    if (-not $origParsed.Metrics.Contains($reqMetric)) {
        throw "ABORT (FAIL CLOSED): Original baseline missing required metric '$reqMetric'."
    }
}

# 3c. Explicitly validate ORIGINAL baseline Tables, Sequences, and Ident sections
$origTableProps = @($origJson.Tables.PSObject.Properties)
if ($origTableProps.Count -ne $script:RmsExpectedTableColumns.Count) {
    throw "ABORT (FAIL CLOSED): Original baseline table count ($($origTableProps.Count)) does not match expected $($script:RmsExpectedTableColumns.Count)."
}
$origTotalCols = 0
foreach ($prop in $origTableProps) {
    $tName = $prop.Name
    $tVal  = $prop.Value
    if (-not $script:RmsExpectedTableColumns.Contains($tName)) {
        throw "ABORT (FAIL CLOSED): Original baseline contains unexpected table '$tName'."
    }
    $expCols = $script:RmsExpectedTableColumns[$tName]
    if ($null -eq $tVal -or
        $null -eq $tVal.RowCount -or -not ($tVal.RowCount -is [int] -or $tVal.RowCount -is [long]) -or [int64]$tVal.RowCount -lt 0 -or
        $null -eq $tVal.ColumnCount -or -not ($tVal.ColumnCount -is [int] -or $tVal.ColumnCount -is [long]) -or [int]$tVal.ColumnCount -ne $expCols -or
        [string]$tVal.FormatVersion -ne 'RMS-FP-v2' -or
        [string]$tVal.Sha256 -notmatch '^[0-9a-f]{64}$' -or
        [string]$tVal.SchemaSha256 -notmatch '^[0-9a-f]{64}$') {
        throw "ABORT (FAIL CLOSED): Original baseline contains invalid RMS-FP-v2 fingerprint metadata for table '$tName'."
    }
    $origTotalCols += [int]$tVal.ColumnCount
    $origParsed.Tables[$tName] = [ordered]@{
        FormatVersion = [string]$tVal.FormatVersion
        RowCount      = [int64]$tVal.RowCount
        ColumnCount   = [int]$tVal.ColumnCount
        Sha256        = [string]$tVal.Sha256
        SchemaSha256  = [string]$tVal.SchemaSha256
    }
}
if ($origTotalCols -ne 57) {
    throw "ABORT (FAIL CLOSED): Original baseline column total ($origTotalCols) does not match expected 57."
}

$origSeqProps = @($origJson.Sequences.PSObject.Properties)
foreach ($sp in $origSeqProps) {
    if ($null -eq $sp.Value -or -not ($sp.Value -is [int] -or $sp.Value -is [long])) {
        throw "ABORT (FAIL CLOSED): Original baseline sequence '$($sp.Name)' has non-integer or malformed value."
    }
    $origParsed.Sequences[$sp.Name] = [long]$sp.Value
}
foreach ($reqSeq in @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')) {
    if (-not $origParsed.Sequences.Contains($reqSeq)) {
        throw "ABORT (FAIL CLOSED): Original baseline missing required sequence '$reqSeq'."
    }
}
if ($origParsed.Sequences.Count -ne 2) {
    throw "ABORT (FAIL CLOSED): Original baseline sequence count ($($origParsed.Sequences.Count)) does not match expected 2."
}
foreach ($ip in @($origJson.Ident.PSObject.Properties)) {
    if ($null -eq $ip.Value -or -not ($ip.Value -is [int] -or $ip.Value -is [long])) {
        throw "ABORT (FAIL CLOSED): Original baseline identity '$($ip.Name)' has non-integer or malformed value."
    }
    $origParsed.Ident[$ip.Name] = [long]$ip.Value
}
if (-not $origParsed.Ident.Contains('Statuses')) {
    throw "ABORT (FAIL CLOSED): Original baseline missing required IDENT.Statuses value."
}

# Bind original baseline as a ReadOnly PowerShell variable (prevents reassignment; nested OrderedDictionaries are never mutated by this procedure; $preState/$preLog/$preStatePath remain untouched)
if ($null -ne (Get-Variable -Name 'originalPreState' -Scope Local -ErrorAction SilentlyContinue)) {
    Remove-Variable -Name 'originalPreState' -Scope Local -Force
}
Set-Variable -Name 'originalPreState' -Value $origParsed -Option ReadOnly

# 4. Capture restored database state into a NEW $restoredState variable
$recoveryQuery = @"
SET NOCOUNT ON;
SELECT N'META|CapturedUtc|' + CONVERT(nvarchar(30), SYSUTCDATETIME(), 126)
UNION ALL SELECT N'META|DatabaseState|' + (state_desc COLLATE DATABASE_DEFAULT) FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|UserAccess|' + (user_access_desc COLLATE DATABASE_DEFAULT) FROM sys.databases WHERE name = N'RMS'
UNION ALL SELECT N'META|EFHistory|' + ISNULL(CAST(OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') AS nvarchar(30)), N'NULL')
UNION ALL SELECT N'METRIC|UserTables|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.tables WHERE is_ms_shipped = 0
UNION ALL SELECT N'METRIC|DisabledOrUntrustedChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints WHERE is_disabled = 1 OR is_not_trusted = 1
UNION ALL SELECT N'METRIC|DisabledTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE is_disabled = 1
UNION ALL SELECT N'METRIC|TotalChecks|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.check_constraints
UNION ALL SELECT N'METRIC|TotalTriggers|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.triggers WHERE parent_class = 1
UNION ALL SELECT N'METRIC|ConvergedEmpIndexes|' + CAST(COUNT(*) AS nvarchar(30)) FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Employees') AND name IN (N'IX_Employees_DepartmentID', N'IX_Employees_ManagerId')
UNION ALL SELECT N'SEQ|' + (name COLLATE DATABASE_DEFAULT) + N'|' + CAST(CAST(current_value AS bigint) AS nvarchar(30)) FROM sys.sequences WHERE is_ms_shipped = 0
UNION ALL SELECT N'IDENT|Statuses|' + ISNULL(CAST(CAST(IDENT_CURRENT(N'dbo.Statuses') AS bigint) AS nvarchar(30)), N'NULL');
"@

$recOut  = sqlcmd -S "(localdb)\MSSQLLocalDB" -d RMS -E -b -h -1 -W -Q $recoveryQuery 2>&1
$recExit = $LASTEXITCODE
if ($recExit -ne 0) {
    $recOut | ForEach-Object { Write-Host $_ }
    throw "ABORT (FAIL CLOSED): Recovery verification sqlcmd failed (exit code $recExit). Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
}

$recLines = @($recOut | ForEach-Object { $_.ToString().Trim() } | Where-Object { $_ -ne '' })
if ($recLines.Count -eq 0) {
    throw "ABORT (FAIL CLOSED): Recovery verification SQL query returned empty output. Keep maintenance mode ENABLED and do NOT start RMS-BACKEND."
}

$restoredState = [ordered]@{
    FingerprintVersion = $script:RmsFingerprintVersion
    Meta               = [ordered]@{}
    Metrics            = [ordered]@{}
    Tables             = [ordered]@{}
    Sequences          = [ordered]@{}
    Ident              = [ordered]@{}
}

foreach ($line in $recLines) {
    $p = $line -split '\|'
    switch ($p[0]) {
        'META' {
            if ($p.Count -ne 3 -or [string]::IsNullOrWhiteSpace($p[1]) -or [string]::IsNullOrWhiteSpace($p[2])) {
                throw "ABORT (FAIL CLOSED): Recovery verification malformed META record '$line'."
            }
            if ($restoredState.Meta.Contains($p[1])) { throw "ABORT (FAIL CLOSED): Recovery verification duplicate META key '$($p[1])'." }
            $restoredState.Meta[$p[1]] = $p[2]
        }
        'METRIC' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT (FAIL CLOSED): Recovery verification malformed METRIC record '$line'."
            }
            if ($restoredState.Metrics.Contains($p[1])) { throw "ABORT (FAIL CLOSED): Recovery verification duplicate METRIC key '$($p[1])'." }
            $restoredState.Metrics[$p[1]] = [int]$p[2]
        }
        'SEQ' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT (FAIL CLOSED): Recovery verification malformed SEQ record '$line'."
            }
            if ($restoredState.Sequences.Contains($p[1])) { throw "ABORT (FAIL CLOSED): Recovery verification duplicate SEQ key '$($p[1])'." }
            $restoredState.Sequences[$p[1]] = [long]$p[2]
        }
        'IDENT' {
            if ($p.Count -ne 3 -or $p[2] -notmatch '^-?\d+$') {
                throw "ABORT (FAIL CLOSED): Recovery verification malformed IDENT record '$line'."
            }
            if ($restoredState.Ident.Contains($p[1])) { throw "ABORT (FAIL CLOSED): Recovery verification duplicate IDENT key '$($p[1])'." }
            $restoredState.Ident[$p[1]] = [long]$p[2]
        }
        default {
            throw "ABORT (FAIL CLOSED): Recovery verification unexpected SQL output line '$line'."
        }
    }
}

$recFpConnString      = "Server=(localdb)\MSSQLLocalDB;Database=RMS;Integrated Security=True;ApplicationIntent=ReadOnly;Pooling=false;"
$restoredState.Tables = Get-RmsAllTableFingerprints -ConnectionString $recFpConnString

# 5. Compare restored database state against BOTH $originalPreState and fixed pre-adoption invariants
$recFailures = @()
if ([string]::IsNullOrWhiteSpace($restoredState.Meta['CapturedUtc'])) { $recFailures += "Missing restored META.CapturedUtc" }
if ($restoredState.Meta['DatabaseState'] -ne 'ONLINE')     { $recFailures += "Expected DatabaseState=ONLINE, got '$($restoredState.Meta['DatabaseState'])'" }
if ($restoredState.Meta['UserAccess'] -ne 'MULTI_USER')    { $recFailures += "Expected UserAccess=MULTI_USER, got '$($restoredState.Meta['UserAccess'])'" }
if ($restoredState.Meta['EFHistory'] -ne 'NULL')           { $recFailures += "Expected EFHistory=NULL, got '$($restoredState.Meta['EFHistory'])'" }
if ($restoredState.Meta['DatabaseState'] -ne $originalPreState.Meta['DatabaseState']) { $recFailures += "META.DatabaseState mismatch vs original: original=$($originalPreState.Meta['DatabaseState']), restored=$($restoredState.Meta['DatabaseState'])" }
if ($restoredState.Meta['UserAccess'] -ne $originalPreState.Meta['UserAccess'])       { $recFailures += "META.UserAccess mismatch vs original: original=$($originalPreState.Meta['UserAccess']), restored=$($restoredState.Meta['UserAccess'])" }
if ($restoredState.Meta['EFHistory'] -ne $originalPreState.Meta['EFHistory'])         { $recFailures += "META.EFHistory mismatch vs original: original=$($originalPreState.Meta['EFHistory']), restored=$($restoredState.Meta['EFHistory'])" }

$metricComparisons = [ordered]@{}
foreach ($k in $expectedPreAdoptionMetrics.Keys) {
    $origVal = $originalPreState.Metrics[$k]
    $invVal  = $expectedPreAdoptionMetrics[$k]
    if (-not $restoredState.Metrics.Contains($k)) {
        $recFailures += "Missing restored METRIC.$k"
        $metricComparisons[$k] = [ordered]@{
            Original          = $origVal
            Restored          = $null
            ExpectedInvariant = $invVal
            MatchesOriginal   = $false
            MatchesInvariant  = $false
        }
        continue
    }
    $restVal    = $restoredState.Metrics[$k]
    $matchOrig  = ($restVal -eq $origVal)
    $matchInv   = ($restVal -eq $invVal)
    if (-not $matchOrig) {
        $recFailures += "METRIC.$k mismatch vs original baseline: original=$origVal, restored=$restVal"
    }
    if (-not $matchInv) {
        $recFailures += "METRIC.$k mismatch vs fixed invariant: expected=$invVal, restored=$restVal"
    }
    $metricComparisons[$k] = [ordered]@{
        Original          = $origVal
        Restored          = $restVal
        ExpectedInvariant = $invVal
        MatchesOriginal   = $matchOrig
        MatchesInvariant  = $matchInv
    }
}
if ($restoredState.Metrics.Count -ne $expectedPreAdoptionMetrics.Count -or $restoredState.Metrics.Count -ne $originalPreState.Metrics.Count) {
    $recFailures += "Restored metric key count mismatch: original=$($originalPreState.Metrics.Count), restored=$($restoredState.Metrics.Count), expected=$($expectedPreAdoptionMetrics.Count)"
}

$tableComparisons   = [ordered]@{}
$recTotalCols       = 0
foreach ($tbl in @($script:RmsExpectedTableColumns.Keys | Sort-Object)) {
    if (-not $originalPreState.Tables.Contains($tbl)) {
        $recFailures += "Missing original baseline TABLE.$tbl record"
        continue
    }
    if (-not $restoredState.Tables.Contains($tbl)) {
        $recFailures += "Missing restored TABLE.$tbl fingerprint record"
        continue
    }
    $origT = $originalPreState.Tables[$tbl]
    $restT = $restoredState.Tables[$tbl]
    $expC  = $script:RmsExpectedTableColumns[$tbl]

    $verMatch    = ($restT.FormatVersion -eq $origT.FormatVersion -and $restT.FormatVersion -eq 'RMS-FP-v2')
    $colMatch    = ($restT.ColumnCount -eq $origT.ColumnCount -and $restT.ColumnCount -eq $expC)
    $rowMatch    = ($restT.RowCount -eq $origT.RowCount)
    $dataMatch   = ($restT.Sha256 -match '^[0-9a-f]{64}$' -and $restT.Sha256 -eq $origT.Sha256)
    $schemaMatch = ($restT.SchemaSha256 -match '^[0-9a-f]{64}$' -and $restT.SchemaSha256 -eq $origT.SchemaSha256)

    if (-not $verMatch)    { $recFailures += "TABLE.$tbl FormatVersion mismatch: original=$($origT.FormatVersion), restored=$($restT.FormatVersion), expected=RMS-FP-v2" }
    if (-not $colMatch)    { $recFailures += "TABLE.$tbl ColumnCount mismatch: original=$($origT.ColumnCount), restored=$($restT.ColumnCount), expected=$expC" }
    if (-not $rowMatch)    { $recFailures += "TABLE.$tbl RowCount mismatch: original=$($origT.RowCount), restored=$($restT.RowCount)" }
    if (-not $dataMatch)   { $recFailures += "TABLE.$tbl Sha256 mismatch: original=$($origT.Sha256), restored=$($restT.Sha256)" }
    if (-not $schemaMatch) { $recFailures += "TABLE.$tbl SchemaSha256 mismatch: original=$($origT.SchemaSha256), restored=$($restT.SchemaSha256)" }

    $recTotalCols += $restT.ColumnCount
    $tableComparisons[$tbl] = [ordered]@{
        OriginalFormatVersion = $origT.FormatVersion
        RestoredFormatVersion = $restT.FormatVersion
        OriginalRowCount      = $origT.RowCount
        RestoredRowCount      = $restT.RowCount
        OriginalColumnCount   = $origT.ColumnCount
        RestoredColumnCount   = $restT.ColumnCount
        OriginalSha256        = $origT.Sha256
        RestoredSha256        = $restT.Sha256
        DataSha256Match       = $dataMatch
        OriginalSchemaSha256  = $origT.SchemaSha256
        RestoredSchemaSha256  = $restT.SchemaSha256
        SchemaSha256Match     = $schemaMatch
    }
}
if ($restoredState.Tables.Count -ne $originalPreState.Tables.Count -or $restoredState.Tables.Count -ne $script:RmsExpectedTableColumns.Count) {
    $recFailures += "Table fingerprint count mismatch: original=$($originalPreState.Tables.Count), restored=$($restoredState.Tables.Count), expected=$($script:RmsExpectedTableColumns.Count)"
}
if ($recTotalCols -ne 57) {
    $recFailures += "Total restored column count mismatch: expected 57, got $recTotalCols"
}

$seqComparisons = [ordered]@{}
foreach ($seq in @('RMS_EmployeeIdSequence', 'RMS_TransactionIdSequence')) {
    if (-not $restoredState.Sequences.Contains($seq)) {
        $recFailures += "Missing restored SEQ.$seq"
        $seqComparisons[$seq] = [ordered]@{ Original = $originalPreState.Sequences[$seq]; Restored = $null; Match = $false }
    }
    else {
        $sMatch = ($restoredState.Sequences[$seq] -eq $originalPreState.Sequences[$seq])
        if (-not $sMatch) {
            $recFailures += "SEQ.$seq current_value mismatch: original=$($originalPreState.Sequences[$seq]), restored=$($restoredState.Sequences[$seq])"
        }
        $seqComparisons[$seq] = [ordered]@{ Original = $originalPreState.Sequences[$seq]; Restored = $restoredState.Sequences[$seq]; Match = $sMatch }
    }
}
if ($restoredState.Sequences.Count -ne $originalPreState.Sequences.Count) {
    $recFailures += "Sequence count mismatch: original=$($originalPreState.Sequences.Count), restored=$($restoredState.Sequences.Count)"
}

$identComparison = [ordered]@{}
if (-not $restoredState.Ident.Contains('Statuses')) {
    $recFailures += "Missing restored IDENT.Statuses"
    $identComparison['Statuses'] = [ordered]@{ Original = $originalPreState.Ident['Statuses']; Restored = $null; Match = $false }
}
else {
    $iMatch = ($restoredState.Ident['Statuses'] -eq $originalPreState.Ident['Statuses'])
    if (-not $iMatch) {
        $recFailures += "IDENT.Statuses mismatch: original=$($originalPreState.Ident['Statuses']), restored=$($restoredState.Ident['Statuses'])"
    }
    $identComparison['Statuses'] = [ordered]@{ Original = $originalPreState.Ident['Statuses']; Restored = $restoredState.Ident['Statuses']; Match = $iMatch }
}

if ($recFailures.Count -gt 0) {
    Write-Host "RECOVERY PARITY VERIFICATION FAILURES:" -ForegroundColor Red
    $recFailures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
    throw "RECOVERY VERIFICATION ABORTED (FAIL CLOSED): $($recFailures.Count) discrepancy/discrepancies detected against original baseline '$originalPreStatePath'. Keep maintenance mode ENABLED, do NOT start RMS-BACKEND, do NOT reopen traffic, and escalate unresolved recovery failures."
}

# 6. Persist separate readback-verified recovery verification artifacts (NEVER modify original Stage C baseline)
$recTs       = Get-Date -Format 'yyyyMMdd_HHmmss'
$recJsonPath = Join-Path $outputsDir "RMS_recovery_verification_$recTs.json"
$recTxtPath  = Join-Path $outputsDir "RMS_recovery_verification_$recTs.txt"

$recoveryReport = [ordered]@{
    Outcome                    = 'PASS'
    FingerprintVersion         = $script:RmsFingerprintVersion
    OriginalFingerprintVersion = $originalPreState.FingerprintVersion
    OriginalBaselinePaths      = [ordered]@{
        PreStateJson = $originalPreStatePath
        PreLogText   = $originalPreLogPath
    }
    OriginalMeta               = $originalPreState.Meta
    RestoredMeta               = $restoredState.Meta
    OriginalCapturedUtc        = $originalPreState.Meta['CapturedUtc']
    RestoredCapturedUtc        = $restoredState.Meta['CapturedUtc']
    VerificationCompletedUtc   = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
    RestoredDatabaseState      = $restoredState.Meta['DatabaseState']
    RestoredUserAccess         = $restoredState.Meta['UserAccess']
    RestoredEFHistory          = $restoredState.Meta['EFHistory']
    StructuralMetrics          = $restoredState.Metrics
    MetricComparisons          = $metricComparisons
    TotalTablesVerified        = $restoredState.Tables.Count
    TotalColumnsVerified       = $recTotalCols
    TableComparisons           = $tableComparisons
    SequenceComparisons        = $seqComparisons
    IdentityComparisons        = $identComparison
}

$recJsonContent = $recoveryReport | ConvertTo-Json -Depth 8
$recTxtLines = @(
    "RECOVERY_VERIFICATION|OUTCOME=PASS|FP_VERSION=$($script:RmsFingerprintVersion)",
    "ORIGINAL_BASELINE_JSON|$originalPreStatePath",
    "ORIGINAL_BASELINE_TXT|$originalPreLogPath",
    "ORIGINAL_CAPTURED_UTC|$($originalPreState.Meta['CapturedUtc'])",
    "RESTORED_CAPTURED_UTC|$($restoredState.Meta['CapturedUtc'])",
    "ORIGINAL_META|STATE=$($originalPreState.Meta['DatabaseState'])|ACCESS=$($originalPreState.Meta['UserAccess'])|EF_HISTORY=$($originalPreState.Meta['EFHistory'])",
    "RESTORED_META|STATE=$($restoredState.Meta['DatabaseState'])|ACCESS=$($restoredState.Meta['UserAccess'])|EF_HISTORY=$($restoredState.Meta['EFHistory'])",
    "TOTAL_TABLES|$($restoredState.Tables.Count)|TOTAL_COLUMNS|$recTotalCols"
)
foreach ($k in $metricComparisons.Keys) {
    $mc = $metricComparisons[$k]
    $recTxtLines += "METRIC_PARITY|$k|ORIG=$($mc.Original)|REST=$($mc.Restored)|EXPECTED=$($mc.ExpectedInvariant)|MATCH_ORIG=$($mc.MatchesOriginal)|MATCH_INV=$($mc.MatchesInvariant)"
}
foreach ($tbl in $tableComparisons.Keys) {
    $tc = $tableComparisons[$tbl]
    $recTxtLines += "TABLE_PARITY|$tbl|ROWS=$($tc.RestoredRowCount)|COLS=$($tc.RestoredColumnCount)|VER=$($tc.RestoredFormatVersion)|DATA_MATCH=$($tc.DataSha256Match)|SCHEMA_MATCH=$($tc.SchemaSha256Match)|ORIG_SHA256=$($tc.OriginalSha256)|REST_SHA256=$($tc.RestoredSha256)|ORIG_SCHEMA=$($tc.OriginalSchemaSha256)|REST_SCHEMA=$($tc.RestoredSchemaSha256)"
}
foreach ($seq in $seqComparisons.Keys) {
    $sc = $seqComparisons[$seq]
    $recTxtLines += "SEQ_PARITY|$seq|ORIG=$($sc.Original)|REST=$($sc.Restored)|MATCH=$($sc.Match)"
}
$recTxtLines += "IDENT_PARITY|Statuses|ORIG=$($identComparison['Statuses'].Original)|REST=$($identComparison['Statuses'].Restored)|MATCH=$($identComparison['Statuses'].Match)"
$recTxtContent = $recTxtLines -join [Environment]::NewLine

Save-VerifiedEvidenceFile -DestinationPath $recJsonPath -Content $recJsonContent
Save-VerifiedEvidenceFile -DestinationPath $recTxtPath  -Content $recTxtContent

# Additional JSON deserialization readback verification on finalized recovery report
$recJsonVerify = [System.IO.File]::ReadAllText($recJsonPath, $recUtf8Strict) | ConvertFrom-Json -ErrorAction Stop
$recMetricPropsVerify = @($recJsonVerify.MetricComparisons.PSObject.Properties)
if ($recJsonVerify.Outcome -ne 'PASS' -or
    $recJsonVerify.FingerprintVersion -ne 'RMS-FP-v2' -or
    $recMetricPropsVerify.Count -ne $expectedPreAdoptionMetrics.Count -or
    [int]$recJsonVerify.TotalTablesVerified -ne 9 -or
    [int]$recJsonVerify.TotalColumnsVerified -ne 57) {
    throw "ABORT (FAIL CLOSED): Finalized recovery verification JSON '$recJsonPath' failed readback structure validation. Keep maintenance mode ENABLED."
}

Write-Host $recTxtContent
Write-Host "RECOVERY VERIFICATION PASS: Restored RMS database matched both the original RMS-FP-v2 baseline and fixed pre-adoption invariants across all 6 metrics, 9 tables / 57 columns (data & schema SHA-256), both sequences, and Statuses identity. Separate recovery evidence saved and readback-verified ($recJsonPath, $recTxtPath); original baseline untouched ($originalPreStatePath)." -ForegroundColor Green
```

   - **Recovery Success Gate:** The restored `RMS` database may be considered ready for Step 4 (application restart) **only after** all six conditions pass: (1) original baseline `Meta`/`Metrics` validation and restored SQL state assertions pass (`ONLINE`, `MULTI_USER`, `EFHistory = NULL`, and all 6 metrics match **both** `$originalPreState.Metrics` and the fixed pre-adoption invariants: `UserTables = 9`, `DisabledOrUntrustedChecks = 0`, `DisabledTriggers = 0`, `TotalChecks = 13`, `TotalTriggers = 5`, `ConvergedEmpIndexes = 0`), (2) all 9 `RMS-FP-v2` table data SHA-256 fingerprints match the original Stage C baseline, (3) all 9 schema SHA-256 fingerprints and 57 column counts match, (4) both sequences match, (5) `Statuses` identity matches, and (6) separate recovery verification evidence (`RMS_recovery_verification_<timestamp>.json` and `.txt`, including original/restored metric comparisons) is saved and readback-verified without altering the original Stage C baseline. If **any** check fails, keep maintenance mode active, do **not** start `RMS-BACKEND`, do **not** reopen traffic, and escalate unresolved recovery failures.
4. **Reopen the application after recovery (ONLY after Step 3 Recovery Verification PASS — NEVER trigger a second database restore on an application-only startup failure):**
   1. **Confirm Stage A external ingress isolation remains active:** Verify the external controls recorded in Stage A (`$ingressIsolationRecord`) continue blocking both the public gateway/reverse proxy and direct backend listener ports (`5190`, `7167`, and any configured custom ports), permitting only the authorized operator testing source. If external isolation cannot be confirmed, **ABORT and do not start `RMS-BACKEND`.**
   2. **Run Stage K Gate 2 effective connection-target and `'http'` launch-profile validation BEFORE startup:** Ensure `Assert-RmsMigrationWorkingDirAndTarget` is loaded (if the PowerShell session restarted, define ONLY the helper function from Stage F without executing Stage F migrations), validate profile `'http'` (`commandName = "Project"`, `applicationUrl = "http://localhost:5190"`) in `RMS-BACKEND/Properties/launchSettings.json`, and execute `Assert-RmsMigrationWorkingDirAndTarget -StageLabel 'Stage K' -UseLaunchProfile -LaunchProfileName 'http'`. If validation fails, **ABORT before starting `RMS-BACKEND`.**
   3. **Start `RMS-BACKEND` explicitly with the validated launch profile:** Run `dotnet run --project RMS-BACKEND --launch-profile http` (or, if `'https'` was explicitly validated in step 2, `--launch-profile https`) under active external isolation and confirm clean startup with zero EF Core or SQL Server exceptions.
   4. **Perform fresh post-startup independent external isolation probes BEFORE any smoke checks:** Immediately after `RMS-BACKEND` is actively listening, probe **both** the public gateway/reverse proxy and the active direct backend listener (`5190`, plus `7167` if `'https'` was selected, and any custom ports) from an independent external client / separate network path, and record the Stage K post-startup observation and UTC timestamp separately from Stage A. **If either path permits normal external user access, immediately abort smoke testing, stop `RMS-BACKEND` safely, preserve external maintenance isolation, and investigate.**
   5. **Execute read-only smoke checks ONLY after both post-startup external probes pass:** Run Stage K Phase K.1 strictly read-only smoke checks (and optional Phase K.2 only if separately authorized; do **not** require Stage J `$postLog`, because the database was rolled back to pre-adoption Stage C parity).
   6. **Complete recovery / Stage L sign-off BEFORE reopening traffic:** Archive the Stage A and Stage K post-startup isolation records, the untouched original Stage C baseline (`$originalPreStatePath`), the Stage D backup pair + manifest, the separate Recovery Step 3 PASS report (`$recJsonPath`, `$recTxtPath`), the smoke-test results, and the rollback root cause (marking the Stage L `Stage J Dual Verification` row `N/A — Rolled Back` and `Recovery / Rollback Status` as `Executed & Recovery Parity PASS`). Obtain explicit change-approver reopen authorization, remove external ingress isolation, and record the exact UTC traffic-reopen timestamp before scheduling any future retry.
