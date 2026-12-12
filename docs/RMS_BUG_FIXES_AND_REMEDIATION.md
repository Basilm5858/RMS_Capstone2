# RMS — Bug Fixes, Security Remediation, and Technical Handoff Reference

> **Handoff Branch:** `team/rms-ready-for-review` (branched from `security/password-session-race-hardening` at `99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b`)
> **Scope:** Independent technical reference covering remediated business logic defects, password and session security hardening, EF Core schema convergence and operational reliability controls, verified test evidence, and remaining limitations.
> **Important Notice:** Live production/development `RMS` database adoption has **not** been performed, the original `RMS` database was **never accessed** during handoff validation, and legacy plaintext password fallback remains **enabled** and **not authorized for removal**.

---

## 1. Executive Summary

### What Was Wrong with RMS
Independent audits of the Request Management System (RMS) identified three major categories of defects and operational risks:

1. **Core Leave-Policy, Authorization, Validation, and Manager-Lifecycle Bugs (6 defects):**
   - HR and Board users could self-approve or self-reject their own leave requests.
   - Unpaid Leave (`TransactionTypes.Id = 5`) incorrectly carried `Sign = -1` (deducting paid balance) while Bonus Leave (`Id = 4`) could be self-requested and approved through the ordinary employee request workflow.
   - Sick Leave (`Id = 1`, `Sign = 0`) displayed `calculatedDays = 0` because display day calculation multiplied by `Sign`.
   - `Transactions.ResponseMessage` was `nvarchar(500)` in SQL/model while DTO validation and `RequestDecisionAudit.ResponseMessage` allowed up to `1000` characters, causing truncation/SQL errors on 501–1000 character responses.
   - Cross-year leave requests evaluated leave balance against `yearEnd` rather than per-year segments and allowed stale previous-year pending requests to skew current-year availability, while concurrent Create/Update could overspend balances.
   - Updating an employee whose manager had been soft-deleted blocked unrelated edits; soft-deleting an employee failed to recalculate the former manager's role; and `RecalculateAllManagers` included deleted employees and never demoted managers with zero remaining active reports.
2. **Password Storage, Verification, Migration, and Session-Race Vulnerabilities:**
   - Initial HR bootstrap provisioning (`InitialAdminProvisioner`), HR employee creation (`EmployeesController.CreateEmployee`), and password change (`AuthController.ChangePassword`) stored passwords in plaintext, and `ChangePassword` compared credentials with raw string equality.
   - `PasswordProtector.Verify` returned only a boolean and could not trigger opportunistic migration of legacy plaintext rows or Identity hash parameter upgrades, nor distinguish unknown encoded hash formats from plaintext.
   - A TOCTOU race existed between `AuthController.Login` (`AuthenticateAsync` → `SessionService.IssueAsync`) and `AuthController.ChangePassword` (password update + session revocation), allowing a concurrent login to mint a valid session after a password change committed.
3. **Database Schema & Adoption Reliability Gaps:**
   - The legacy database relied on manual numbered SQL scripts (`001`–`010`) with no EF Core migration baseline, no structural verifier, and no fail-closed adoption/recovery procedures.

### What Has Been Fixed
- All **6 original business logic bugs** were fixed in commit `b91153297fa174e293c6bb704e7b3224e91ddeaf` and backed by isolated disposable-database integration tests (`c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`).
- All **application password write paths** (`InitialAdminProvisioner`, `EmployeesController.CreateEmployee`, `AuthController.ChangePassword`, `DemoDataSeeder`, and opportunistic rehash-on-success in `EmployeeRepository`) now store ASP.NET Core Identity V3 PBKDF2-HMAC-SHA512 salted hashes (`100_000` iterations, `AQAAAA*`, fitting `nvarchar(200)`).
- **Safe opportunistic migration & rehash-on-success** (`effe3b930af1752a6e9473d9ea2576267226e348`, hardened in `99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b`) upgrades verified legacy plaintext passwords, Identity V2 hashes, lower-iteration Identity V3 hashes, and legacy-PRF (e.g., HMAC-SHA256) Identity V3 hashes using atomic `COLLATE Latin1_General_BIN2` + `DATALENGTH` conditional updates, fail-closed handling of malformed `AQAAAA*`/V2/unsupported encoded formats, and zero unnecessary rewrites for current hashes.
- **Atomic Login / ChangePassword Coordination** (`99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b`) eliminates the session-issuance race via a shared SQL Server `UPDLOCK, HOLDLOCK` per-employee PK row lock in identical lock order (`dbo.Employees` → `dbo.AuthSessions`) over the shared scoped `ApplicationDbContext`.
- **EF Core Baseline, Convergence, Verification CLI, and Hardened Live Adoption Runbook** (`701cf34` through `b148051`) provide dual-path schema convergence, read-only structural verification (`--verify-converged-schema`), lossless data/schema fingerprinting (`RMS-FP-v2`), backup identity manifests (`RMS-BAK-v1`), external isolation probes, and launch-profile target guards without startup auto-migration.

### Current Readiness Status
- **Status:** **`READY FOR TEAM CODE REVIEW`** (validated via clean Release backend build, clean production frontend build, 123/123 DB-free backend tests, 13/13 DB-free frontend tests, and 174/174 isolated disposable-DB integration tests with 0 leaked databases).
- **Not Yet Performed / Not Authorized:** Live adoption against the original `RMS` database has **not** been executed, and legacy plaintext fallback removal is **not** authorized.

---

## 2. Original Business Logic Bugs

Each of the six originally identified business defects was independently verified in both Git history (`b91153297fa174e293c6bb704e7b3224e91ddeaf` and `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`) and current `HEAD` source code.

### Bug B-1 — HR / Board Self-Approval and Self-Rejection Loophole
- **Original Incorrect Behavior:** `RequestStateMachineService.CanApprove` and `CanReject` allowed any user with role `"HR"` or `"Board"` to approve or reject *any* non-final request—including their own leave requests—because neither method accepted or checked `requestOwnerId` against `approverId`.
- **Root Cause:** Missing self-decision guard (`requestOwnerId == approverId`) in `IRequestStateMachineService` / `RequestStateMachineService`, and `TransactionService` did not pass `transaction.EmployeeId` to the state machine.
- **Corrected Behavior:** `CanApprove` and `CanReject` now take `int requestOwnerId` and immediately return `false` when `requestOwnerId == approverId`, blocking self-approval and self-rejection for all roles (Employee, Manager, HR, Board) while allowing HR/Board to decide other employees' requests.
- **Affected Files, Classes, Methods, and Current Lines:**
  - `RMS-BACKEND/Services/RequestStateMachineService.cs` — `IRequestStateMachineService` (`L32–L33`), `RequestStateMachineService.CanApprove` (`L77–L93`, guard at `L79`), `RequestStateMachineService.CanReject` (`L98–L114`, guard at `L100`).
  - `RMS-BACKEND/Services/TransactionService.cs` — `TransactionService.ApproveTransactionAsync` (`L208–L210`), `TransactionService.RejectTransactionAsync` (`L253–L255`).
- **Related Commits:** `b91153297fa174e293c6bb704e7b3224e91ddeaf` (fix), `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d` (integration test).
- **Verifying Tests:**
  - DB-free unit tests: `ManagerDecisionTests.Manager_may_decide_only_for_direct_reports_and_never_themself`, `ManagerDecisionTests.Organization_approvers_cannot_approve_or_reject_their_own_request`.
  - Disposable-DB integration test: `SixBugsRemediationIntegrationTests.HR_cannot_self_approve_or_self_reject_via_API_but_can_approve_other_employees`.

### Bug B-2 — Unpaid Leave and Bonus Leave Policy / Calculation Bugs
- **Original Incorrect Behavior:**
  1. Unpaid Leave (`TransactionTypes.Id = 5`) was seeded with `Sign = -1`, causing approved unpaid leave to deduct from paid annual leave balance and blocking employees with zero balance or in probation from submitting unpaid leave.
  2. Bonus Leave (`TransactionTypes.Id = 4`, `Sign = +1`) could be self-requested by ordinary employees via `POST/PUT /api/transactions` and approved through `ApproveTransactionAsync`, letting employees inflate their own leave balance.
- **Root Cause:** Wrong `Sign` seed value for Unpaid Leave in `database-setup.sql` / legacy DB, and missing type-`4` workflow guard in `TransactionRequestValidator` and `TransactionService`.
- **Corrected Behavior:**
  1. Unpaid Leave (`Id = 5`) uses `Sign = 0` (`database-setup.sql`, `RMS-BACKEND/Database/010_leave_policy_and_response_message.sql:L12`, and EF baseline `20261125205907_InitialRmsSchema.cs`), so `TransactionRequestValidator.ValidateAsync` (`L51`: `if (type.Sign >= 0) return;`) permits unpaid leave at zero balance and during probation without deducting paid balance.
  2. `TransactionRequestValidator.ValidateAsync` (`L24–L25`) rejects `type.Id == 4` on create/update, and `TransactionService.ApproveTransactionAsync` (`L195–L196`) rejects approving `TransactionTypesID == 4` through the employee request workflow.
- **Affected Files, Classes, Methods, and Current Lines:**
  - `RMS-BACKEND/Services/TransactionRequestValidator.cs` — `TransactionRequestValidator.ValidateAsync` (`L24–L25`, `L51`).
  - `RMS-BACKEND/Services/TransactionService.cs` — `TransactionService.ApproveTransactionAsync` (`L195–L196`).
  - `RMS-BACKEND/Database/010_leave_policy_and_response_message.sql` (`L12–L14`) & `database-setup.sql` & `RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs`.
- **Related Commits:** `b91153297fa174e293c6bb704e7b3224e91ddeaf`, `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`, `701cf3456c0f04c1f75fee9c52ed0445e96dce16`.
- **Verifying Tests:**
  - DB-free unit test: `LeavePolicyTests.Unpaid_leave_has_visible_days_but_no_paid_balance_impact`.
  - Disposable-DB integration tests: `SixBugsRemediationIntegrationTests.Unpaid_leave_succeeds_at_zero_balance_and_during_probation_without_deducting_paid_balance`, `SixBugsRemediationIntegrationTests.Ordinary_employee_cannot_request_bonus_leave_via_create_or_update`.

### Bug B-3 — Sick Leave Calculated Days Always Returning Zero
- **Original Incorrect Behavior:** Sick Leave (`Id = 1`, `Unit = 1`, `Sign = 0`) and other `Sign = 0` leave types displayed `calculatedDays = 0` in API responses (`TransactionResponseDto.CalculatedDays`), hiding actual requested duration.
- **Root Cause:** `LeaveCalculationService.CalculateLeaveDays` multiplied `Unit * daysDifference * Sign`, conflating display duration with paid-balance impact (`Sign = 0` zeroed out display days).
- **Corrected Behavior:** Separated display duration from balance impact:
  - `LeaveCalculationService.CalculateLeaveDays` (`L20–L29`) computes `Unit * daysDifference` independent of `Sign` (used by `TransactionService.MapToDto` at `L357–L359`).
  - `LeaveCalculationService.CalculateBalanceImpact` (`L31–L32`) computes `CalculateLeaveDays(...) * transactionType.Sign` (used by `LeaveBalanceService.BuildBalance` at `L107` and `TransactionRequestValidator.ValidateAsync` at `L59, L72`).
- **Affected Files, Classes, Methods, and Current Lines:**
  - `RMS-BACKEND/Services/LeaveCalculationService.cs` — `ILeaveCalculationService` (`L7–L8`), `LeaveCalculationService.CalculateLeaveDays` (`L20–L29`), `LeaveCalculationService.CalculateBalanceImpact` (`L31–L32`).
  - `RMS-BACKEND/Services/LeaveBalanceService.cs` — `LeaveBalanceService.BuildBalance` (`L107`).
  - `RMS-BACKEND/Services/TransactionService.cs` — `TransactionService.MapToDto` (`L357–L359`).
  - `RMS-BACKEND/Services/TransactionRequestValidator.cs` — `TransactionRequestValidator.ValidateAsync` (`L59–L60`, `L72–L73`).
- **Related Commits:** `b91153297fa174e293c6bb704e7b3224e91ddeaf`, `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`.
- **Verifying Tests:**
  - DB-free unit test: `LeavePolicyTests.Sick_leave_has_visible_days_but_no_paid_balance_impact`.
  - Disposable-DB integration test: `SixBugsRemediationIntegrationTests.Sick_leave_and_half_day_return_actual_calculatedDays_and_sick_leave_does_not_deduct_balance`.

### Bug B-4 — `ResponseMessage` Database Length Mismatch
- **Original Incorrect Behavior:** `ApproveRejectRequestDto.ResponseMessage` and `TransactionService` (`ApproveTransactionAsync` / `RejectTransactionAsync`) validated up to `1000` characters (matching `RequestDecisionAudit.ResponseMessage` `nvarchar(1000)`), but `dbo.Transactions.ResponseMessage` and `Transaction.ResponseMessage` were capped at `nvarchar(500)`, causing SQL truncation failures for 501–1000 character decision messages.
- **Root Cause:** Schema and EF model length mismatch between `Transactions.ResponseMessage` (`500`) and DTO / audit table (`1000`).
- **Corrected Behavior:** Aligned `Transaction.ResponseMessage` (`[MaxLength(1000)]`), `database-setup.sql`, migration script `010_leave_policy_and_response_message.sql` (`ALTER COLUMN ResponseMessage nvarchar(1000) NULL`), EF baseline `20261125205907_InitialRmsSchema.cs`, and `RmsSchemaVerifier` (`ExpectedColumns` `ResponseMessage nvarchar 2000` bytes = 1000 chars) to `1000` characters, rejecting `1001+` with `400 BadRequest`.
- **Affected Files, Classes, Methods, and Current Lines:**
  - `RMS-BACKEND/Models/Transaction.cs` — `Transaction.ResponseMessage` (`L29–L30`).
  - `RMS-BACKEND/Services/TransactionService.cs` — `ApproveTransactionAsync` (`L188–L189`), `RejectTransactionAsync` (`L235–L236`).
  - `RMS-BACKEND/Database/010_leave_policy_and_response_message.sql` (`L8–L11`), `database-setup.sql`, `RMS-BACKEND/Data/RmsSchemaVerifier.cs` (`L90`, `L104`).
- **Related Commits:** `b91153297fa174e293c6bb704e7b3224e91ddeaf`, `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`, `701cf3456c0f04c1f75fee9c52ed0445e96dce16`.
- **Verifying Tests:**
  - DB-free unit tests: `DtoValidationTests.Valid_boundary_inputs_and_route_owned_ids_are_accepted`, `DtoValidationTests.Approval_accepts_route_owned_id_and_rejects_oversized_messages`.
  - Disposable-DB integration test: `SixBugsRemediationIntegrationTests.ResponseMessage_persists_up_to_1000_chars_in_both_tables_and_rejects_1001_with_400`.

### Bug B-5 — Cross-Year Leave Balance, Stale-Pending Validation, and Concurrent Overspend
- **Original Incorrect Behavior:**
  1. Requests spanning December into January were validated against a single year's end balance rather than clipping each year's segment against that segment's accrual (`segmentEnd`), allowing probation/monthly-accrual bypass or miscounting cross-year days.
  2. Stale pending requests from a prior calendar year reduced current-year available balance instead of clipping pending reservations to each leave year.
  3. `UpdateTransactionAsync` acquired only the request lock (`LockRequestAsync`) without the employee-level lock (`LockEmployeeRequestsAsync`), allowing concurrent `Create` and `Update` requests for the same employee to overspend balance.
- **Root Cause:** Single-year balance check without per-year segmentation/clipping in `TransactionRequestValidator`, and missing `LockEmployeeRequestsAsync` in `TransactionService.UpdateTransactionAsync`.
- **Corrected Behavior:**
  1. `TransactionRequestValidator.ValidateAsync` (`L53–L77`) loops `for (var year = startDay.Year; year <= end.Date.Year; year++)`, clips both the requested segment (`segmentStart..segmentEnd`) and overlapping `Pending`/`PendingHR` reservations to `[yearStart, yearEnd]`, evaluates `balances.GetLeaveBalanceAsync(employee.Id, segmentEnd)` (respecting monthly accrual and probation), and rejects if `requestedDays + reservedDays > balance.LeaveBalance + 0.00001`.
  2. `TransactionService.UpdateTransactionAsync` (`L103–L104`) acquires `LockEmployeeRequestsAsync(employeeId)` *before* `LockRequestAsync(request.Id)`, matching `CreateTransactionAsync`'s lock order (`L56`) via SQL Server `sys.sp_getapplock`.
- **Affected Files, Classes, Methods, and Current Lines:**
  - `RMS-BACKEND/Services/TransactionRequestValidator.cs` — `TransactionRequestValidator.ValidateAsync` (`L53–L77`).
  - `RMS-BACKEND/Services/LeaveBalanceService.cs` — `LeaveBalanceService.BuildBalance` (`L101–L110`).
  - `RMS-BACKEND/Services/TransactionService.cs` — `CreateTransactionAsync` (`L55–L58`), `LockEmployeeRequestsAsync` (`L84–L89`), `UpdateTransactionAsync` (`L100–L104`).
- **Related Commits:** `b91153297fa174e293c6bb704e7b3224e91ddeaf`, `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`.
- **Verifying Tests (Disposable-DB Integration):**
  - `SixBugsRemediationIntegrationTests.Cross_year_December_to_January_validates_each_year_segment_independently_with_monthly_accrual`
  - `SixBugsRemediationIntegrationTests.December_only_and_January_only_requests_enforce_monthly_accrual_without_spending_future_yearEnd`
  - `SixBugsRemediationIntegrationTests.Stale_previous_year_pending_does_not_reduce_current_year_while_overlapping_pending_clips_per_year`
  - `SixBugsRemediationIntegrationTests.Probation_employee_cannot_bypass_probation_by_using_yearEnd_accrual`
  - `SixBugsRemediationIntegrationTests.Different_balances_across_years_reject_when_first_year_exhausted_even_if_second_year_sufficient`
  - `SixBugsRemediationIntegrationTests.Concurrent_create_and_update_for_same_employee_cannot_overspend_balance`

### Bug B-6 — Soft-Deleted Manager Reassignment & Manager-Role Lifecycle Consistency
- **Original Incorrect Behavior:**
  1. Updating an employee whose existing `ManagerId` pointed to a soft-deleted manager rejected unrelated edits (such as name/department updates) even when `ManagerId` was unchanged, while reassigning to a *different* soft-deleted manager needed to remain blocked.
  2. Soft-deleting an employee (`DELETE /api/employees/{id}`) did not recalculate the former manager's `EmployeeRole`, leaving managers with zero remaining active reports permanently flagged as `Manager`.
  3. `RecalculateAllManagers` included deleted employees and only promoted employees to `Manager` without demoting managers who no longer had active reports.
- **Root Cause:** Unconditional active-manager check on `UpdateEmployee`, missing `UpdateManagerStatus(previousManagerId)` inside `DeleteEmployee`, and one-way role recalculation including soft-deleted rows.
- **Corrected Behavior:**
  1. `EmployeesController.UpdateEmployee` (`L205–L208`) permits retaining an existing `previousManagerId` during unrelated edits (`isRetainingPreviousManager`) while rejecting assignment to any *new* soft-deleted manager.
  2. `EmployeesController.DeleteEmployee` (`L268–L274`) captures `previousManagerId` and calls `UpdateManagerStatus(previousManagerId)` inside the same transaction.
  3. `EmployeesController.RecalculateAllManagers` (`L293–L317`) and `UpdateManagerStatus` (`L334–L346`) compute manager roles exclusively from `!e.IsDeleted` employees and bidirectionally promote/demote active employees.
- **Affected Files, Classes, Methods, and Current Lines:**
  - `RMS-BACKEND/Controllers/EmployeesController.cs` — `UpdateEmployee` (`L195`, `L205–L208`), `DeleteEmployee` (`L264–L275`), `RecalculateAllManagers` (`L289–L329`), `UpdateManagerStatus` (`L334–L346`).
- **Related Commits:** `b91153297fa174e293c6bb704e7b3224e91ddeaf`, `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d`.
- **Verifying Tests (Disposable-DB Integration):**
  - `SixBugsRemediationIntegrationTests.Soft_deleted_manager_reassignment_unrelated_updates_and_role_consistency_work_end_to_end`
  - `EmployeeLifecycleTests` (2 tests), `AuthorizationTests.Manager_cycle_is_a_validation_error_not_a_server_error`.

---

## 3. Password Security and Authentication

Password storage and authentication hardening was implemented across five incremental commits, all consolidated into `team/rms-ready-for-review`:

### Stage 1 — Initial HR Bootstrap Password Hashing (`bc01300f0622e4984a87f13423135bd144a02a65`)
- **Original Vulnerability:** `InitialAdminProvisioner.RunAsync` assigned the interactively entered password directly to `employee.Password` in plaintext. Additionally, `PasswordProtector.Verify` threw an unhandled `FormatException` on malformed `AQAAAA*` strings.
- **Fix:**
  - Refactored `InitialAdminProvisioner` (`RMS-BACKEND/Security/InitialAdminProvisioner.cs:L10–L46`) to extract testable `ValidateBootstrapPreconditions` and `CreateInitialHrEmployee`, hashing the password with `PasswordProtector.Hash(employee, password)` (`L44`).
  - Hardened `PasswordProtector` (`RMS-BACKEND/Security/PasswordProtector.cs`): added `MaxStoredPasswordLength = 200`, `IdentityV3HashPrefix = "AQAAAA"`, post-hash format/length validation (`Hash`, `L59–L75`), fail-closed `try/catch (FormatException)` on `AQAAAA*` inputs, and constant-time `CryptographicOperations.FixedTimeEquals` for legacy plaintext compatibility.
- **Tests Added:** `InitialAdminProvisionerTests` (7 methods / 9 DB-free cases).

### Stage 2 — Password Lifecycle Write Paths (`03c2e0f8bb16430711f0266f1ec9f293501a25a8`) & Legacy ChangePassword HTTP Test (`bb768bf2c9c5b853b8c0afa96ee0aa4ef83dae59`)
- **Original Vulnerabilities:**
  - `AuthController.ChangePassword` verified the current password using raw string equality (`!=`)—breaking password changes for hashed accounts—and stored the new password in plaintext.
  - `EmployeesController.CreateEmployee` stored newly created employees' initial passwords in plaintext.
- **Fix:**
  - Added `AuthController.TryApplyPasswordChange` (`RMS-BACKEND/Controllers/AuthController.cs:L110–L125`) verifying via `PasswordProtector.Verify` and hashing via `PasswordProtector.Hash`, revoking all active `AuthSessions` inside a transaction.
  - Added `EmployeesController.TrySetInitialPassword` (`RMS-BACKEND/Controllers/EmployeesController.cs:L103–L110`, invoked at `L147`) hashing initial employee passwords via `PasswordProtector.Hash`.
  - Updated `AuthorizationTests.New_employee_and_password_change_store_hashes_and_revoke_the_old_session`, added `PasswordLifecycleTests` (7 methods / 10 DB-free cases), and added `AuthorizationTests.Legacy_plaintext_account_can_change_password_over_http_and_migrates_to_hash` (`bb768bf`, later corrected in `99f62dd`).

### Stage 3 — Opportunistic Legacy Password Migration & Rehash-on-Success (`effe3b930af1752a6e9473d9ea2576267226e348`)
- **Problem Addressed:** Existing legacy plaintext rows remained plaintext at rest until a user voluntarily called `ChangePassword`, and `PasswordProtector.Verify` returned only a boolean without distinguishing upgradeable hashes or unknown encoded formats.
- **Fix:**
  - Introduced `PasswordVerificationStatus` (`Failed`, `Success`, `SuccessRehashNeeded`, `SuccessLegacyPlaintext`) and `PasswordProtector.VerifyDetailed`, `IsSuccess`, `RequiresRehash` while preserving `PasswordProtector.Verify` for existing callers.
  - Updated `EmployeeRepository.AuthenticateAsync` to upgrade `SuccessLegacyPlaintext` and `SuccessRehashNeeded` credentials to Identity V3 PBKDF2-HMAC-SHA512 (`100_000` iterations) via an atomic conditional `ExecuteUpdateAsync` matching `Id`, `!IsDeleted`, `EF.Functions.Collate(e.Password, "Latin1_General_BIN2")`, and `EF.Functions.DataLength(e.Password)`.
  - Handled zero-row concurrent updates by reloading with `AsNoTracking()` and re-verifying against the latest committed value without blindly retrying an overwrite.
  - Defined a fail-closed persistence failure policy matching `AuthController.Login` (`500 {"message":"Login failed"}`, zero sessions issued, safe warning log containing only `EmployeeId` and `ExceptionType`).

### Stage 4 — Login / ChangePassword Atomic Session Coordination, M-1 Fix, and Classification Hardening (`99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b`)
- **Audit Findings Addressed:**
  - **M-1 (Test Path Bypass):** Corrected `AuthorizationTests.Legacy_plaintext_account_can_change_password_over_http_and_migrates_to_hash` (`AuthorizationTests.cs:L125–L210`) to issue the pre-existing session directly via `SessionService.IssueAsync` instead of calling `POST /api/auth/login` first, proving `POST /api/auth/change-password` genuinely migrates an actual plaintext DB row to an Identity V3 hash and revokes the session over HTTP.
  - **M-2 (Login vs. ChangePassword Session-Issuance Race):**
    - Verified `ApplicationDbContext`, `EmployeeRepository`, and `SessionService` share the scoped DbContext (`Program.cs:L21,L38,L42`), enforced programmatically via `SessionService.Context` (`SessionService.cs:L10`) and `ReferenceEquals(_context, sessions.Context)` (`EmployeeRepository.cs:L111–L112`).
    - Added `EmployeeRepository.LockEmployeeCredentialRowAsync` (`EmployeeRepository.cs:L48–L64`) executing `SELECT TOP (1) [Id], [IsDeleted], [Password] FROM [dbo].[Employees] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = @p0`, and `ExecuteConditionalPasswordUpdateAsync` (`L66–L79`).
    - Coordinated `AuthController.Login` (via `EmployeeRepository.AuthenticateAndIssueSessionAsync`, `L105–L228`) and `AuthController.ChangePassword` (`AuthController.cs:L127–L185`) in identical lock order (`dbo.Employees` PK → `dbo.AuthSessions`):
      - **Race A (Login locks first):** Login validates/upgrades and commits its `AuthSession`; waiting `ChangePassword` unblocks, updates the password, and revokes Login's just-created session.
      - **Race B (ChangePassword locks first):** `ChangePassword` updates the password, revokes sessions, and commits; waiting stale `Login` unblocks, reloads the new hash, fails verification (`401`), and creates `0` sessions.
      - Bearer tokens are returned **only after** `CommitAsync()` succeeds (`EmployeeRepository.cs:L210–L212`); rehash or session-insert failures roll back atomically.
  - **L-1 & L-2 (Identity V2/V3 & Structural Encoded-Format Classification):**
    - Added `PasswordProtector.IdentityV3UsesLegacyPrf` (`L305–L318`) flagging verified non-`HMACSHA512` Identity V3 hashes (e.g., historical `HMACSHA256`) as `SuccessRehashNeeded`.
    - Added `PasswordProtector.IsMalformedIdentityV2Candidate` (`L264–L303`) failing closed on corrupted 68-char `A[A-P]...==` and truncated `44..72`-char `A[A-P]` Base64 payloads with `+`/`/`/`=` while preserving ordinary alphanumeric legacy plaintext.
    - Upgraded `PasswordProtector.IsUnsupportedEncodedHashFormat` (`L134–L243`) from naive short-prefix checks to structural format validation (preserving legitimate plaintext sharing prefixes like `$1$`, `$5$`, `$6$`, `$7$`, `$y$`/`$Y$`, `md5:`, `sha1:`, `AQAA`, while failing closed on 24 tested encoded hash formats and unconditionally failing closed on malformed `AQAAAA*`).
  - **L-3 (Expanded Integration Coverage):** Added deterministic disposable-DB tests for Race A (`True`/`False`), Race B (`True`/`False`), Identity V2 and Identity V3 HMAC-SHA256 HTTP upgrades, concurrent soft deletion, trailing-space `DATALENGTH` rejection, and session-insert failure rollback.

*(Also note `DemoDataSeeder.cs:L136,L148` already hashed development demo accounts via `PasswordProtector.Hash`, and `BearerSessionHandler.cs:L27–L70` validates active non-revoked, non-expired sessions for `!IsDeleted` employees without storing plaintext tokens.)*

---

## 4. Database and EF Core Reliability Improvements

The following work is **database infrastructure and operational reliability engineering** (not ordinary application bugs, except where specific runbook defects such as SQL collation mismatches were fixed):

| # | Capability / Control | Implementation & Documentation | Operational Risk Addressed | Key Commits |
|---|---|---|---|---|
| 1 | Initial EF Core baseline migration | `RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs` (`Down()` throws `NotSupportedException`) | Reproducible fresh-DB schema creation matching legacy SQL scripts (`001`–`010`) and preventing destructive baseline rollback. | `701cf34`, `480d88f` |
| 2 | Safe legacy baseline adoption | `RMS-BACKEND/Data/RmsMigrationRunner.cs` (`--apply-migrations --adopt-existing-baseline`) | Baselines an existing `RMS` DB by inserting `__EFMigrationsHistory` only after full read-only structural verification, without re-executing `CREATE TABLE` DDL. | `701cf34`, `40a22ef`, `f2cf314` |
| 3 | Idempotent convergence migration | `RMS-BACKEND/Data/Migrations/20261126160943_ConvergeRmsSchema.cs` (`Down()` throws `NotSupportedException`) | Converges both fresh EF-created databases and adopted legacy databases to an identical set of approved indexes, constraints, and `LoginAttempts` mapping. | `2414dcc`, `d85208a`, `7e21374` |
| 4 | Structural schema verifier | `RMS-BACKEND/Data/RmsSchemaVerifier.cs` (`VerifyBaselineAsync`, `VerifyConvergedAsync`) | Read-only verification of all 9 tables, columns (type/length/precision/scale/nullability/identity), PKs, FKs (`NO_ACTION`), check constraints (enabled & trusted), indexes, `Employees.Code` uniqueness, defaults, sequences, triggers (enabled & definition), required lookup rows, and rejection of unexpected tables/views/procedures/functions/UDTs/triggers/indexes. | `701cf34`, `40a22ef`, `f2cf314`, `7e21374` |
| 5 | Read-only CLI verifier (`--verify-converged-schema`) | `RMS-BACKEND/Data/RmsSchemaVerificationCli.cs`, `RMS-BACKEND/Program.cs:L72–L76` | Enables post-adoption and recovery schema checks without any possibility of invoking migrations or writes (tested against engine-enforced `READ_ONLY` SQL databases); rejects contradictory flags with exit code `2`. | `3a6ac4e`, `70aa9df` |
| 6 | Prevention of startup auto-migration | `RMS-BACKEND/Program.cs:L70–L120` | Application startup never executes `Database.Migrate()` or `EnsureCreated()`; migrations run only via explicit CLI flags guarded by `RmsMigrationRunner.ValidateLocalDevelopmentTarget`. | `701cf34`, `40a22ef` |
| 7 | `RMS-FP-v2` lossless schema/data fingerprints | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` | Replaces lossy string/checksum hashes with lossless SHA-256 table/row/lookup/metadata fingerprints (`RMS-FP-v2`) to prove zero data drift across adoption and recovery. | `7d7fcbd`, `e4c2b27` |
| 8 | `RMS-BAK-v1` backup identity manifest & Recovery Step 2 enforcement | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` | Cryptographically binds pre-adoption `.bak` SHA-256, `BackupSetGUID`, `FirstLSN`/`LastLSN`, and physical volume independence checks (`sys.master_files`), enforced programmatically before restore. | `27803ca`, `20e17c3` |
| 9 | Recovery parity verification | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` | Verifies restored database matches original pre-adoption baseline fingerprints, `Meta`, and `Metrics` parity, and enforces `MOVE` relocation guards. | `83714d9`, `7fe1912`, `20e17c3` |
| 10 | SQL collation conflict remediation | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` | Resolved T-SQL `UNION ALL` collation conflicts in snapshot/fingerprint queries across mixed catalog/user collations. | `f58d69e` |
| 11 | Configuration & Stage K launch-profile target guards | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` (`Assert-RmsMigrationWorkingDirAndTarget`, Stage F/H/I/K) | Resolves effective configuration precedence (`appsettings.json`, `appsettings.Development.json`, User Secrets, env vars, and exact `launchSettings.json` `commandName = Project` profile) before migration or backend startup. | `20e17c3`, `2cbe3bf`, `5f3e345` |
| 12 | External ingress isolation & Stage A/J/K/L operational hardening | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md`, `RMS-BACKEND/Database/MIGRATIONS.md` | Requires Stage A ingress isolation evidence, Stage J pre-startup baseline, Stage K post-startup independent external probes before smoke testing, Stage L sign-off before reopening traffic, and LocalDB UNC/path guidance. | `c1512a8` through `b148051` |
| 13 | Dependency security patch | `RMS-BACKEND/RMS-BACKEND.csproj` (`System.Security.Cryptography.Pkcs 10.0.15`, EF Core `10.0.15`) | Remediated vulnerable `System.Security.Cryptography.Pkcs` dependency and aligned EF Core/ASP.NET Core packages to .NET 10 servicing patches. | `794e0d9`, `da300f5` |

---

## 5. Complete Changed-Files Matrix

| Bug / Finding ID | File Path | Class | Method / Member | What Changed | Related Commit(s) | Tests |
|---|---|---|---|---|---|---|
| B-1 | `RMS-BACKEND/Services/RequestStateMachineService.cs` | `RequestStateMachineService` | `CanApprove`, `CanReject` | Added `requestOwnerId` parameter and `if (requestOwnerId == approverId) return false;` guard. | `b911532` | `ManagerDecisionTests`, `SixBugsRemediationIntegrationTests` |
| B-1, B-2, B-3, B-4, B-5 | `RMS-BACKEND/Services/TransactionService.cs` | `TransactionService` | `UpdateTransactionAsync`, `ApproveTransactionAsync`, `RejectTransactionAsync`, `MapToDto` | Added `LockEmployeeRequestsAsync` before `LockRequestAsync`; blocked Bonus (`Id=4`) approval; passed `transaction.EmployeeId` to `CanApprove`/`CanReject`; removed `Math.Abs` workaround on `CalculateLeaveDays`; enforced 1000-char `ResponseMessage`. | `b911532` | `SixBugsRemediationIntegrationTests` |
| B-2, B-3 | `RMS-BACKEND/Services/LeaveCalculationService.cs` | `LeaveCalculationService` | `CalculateLeaveDays`, `CalculateBalanceImpact` | Separated positive display leave days (`Unit * days`) from signed balance impact (`* Sign`). | `b911532` | `LeavePolicyTests`, `SixBugsRemediationIntegrationTests` |
| B-2, B-3, B-5 | `RMS-BACKEND/Services/LeaveBalanceService.cs` | `LeaveBalanceService` | `BuildBalance` | Switched balance accrual deduction/bonus accumulation to `CalculateBalanceImpact` with per-year date clipping. | `b911532` | `LeaveBalanceBehaviorTests`, `SixBugsRemediationIntegrationTests` |
| B-2, B-5 | `RMS-BACKEND/Services/TransactionRequestValidator.cs` | `TransactionRequestValidator` | `ValidateAsync` | Rejected Bonus Leave (`Id=4`); skipped balance check for `Sign >= 0`; implemented per-year segment & pending-reservation balance validation against `segmentEnd`. | `b911532` | `TransactionValidationTests`, `SixBugsRemediationIntegrationTests` |
| B-4 | `RMS-BACKEND/Models/Transaction.cs` | `Transaction` | `ResponseMessage` | Added `[MaxLength(1000)]` matching DTO and `RequestDecisionAudit`. | `b911532` | `DtoValidationTests`, `SixBugsRemediationIntegrationTests` |
| B-2, B-4 | `RMS-BACKEND/Database/010_leave_policy_and_response_message.sql` & `database-setup.sql` | SQL DDL/DML | Forward migration & seed | Widened `Transactions.ResponseMessage` to `nvarchar(1000)` and set `TransactionTypes.Sign = 0` for Unpaid Leave (`Id=5`). | `b911532` | `SixBugsRemediationIntegrationTests`, `RmsSchemaVerifierTests` |
| B-6, SEC-2 | `RMS-BACKEND/Controllers/EmployeesController.cs` | `EmployeesController` | `TrySetInitialPassword`, `CreateEmployee`, `UpdateEmployee`, `DeleteEmployee`, `RecalculateAllManagers`, `UpdateManagerStatus` | Allowed retaining existing deleted manager during unrelated updates; updated former manager role on soft delete; recalculated active-only manager roles bidirectionally; hashed initial password via `PasswordProtector.Hash`. | `b911532`, `03c2e0f` | `SixBugsRemediationIntegrationTests`, `EmployeeLifecycleTests`, `PasswordLifecycleTests`, `AuthorizationTests` |
| SEC-1 | `RMS-BACKEND/Security/InitialAdminProvisioner.cs` | `InitialAdminProvisioner` | `ValidateBootstrapPreconditions`, `CreateInitialHrEmployee`, `EnsureEmptyRmsAsync`, `RunAsync` | Extracted testable precondition/factory helpers and hashed initial HR password via `PasswordProtector.Hash`. | `bc01300` | `InitialAdminProvisionerTests` |
| SEC-1, SEC-3, L-1, L-2, L-3 | `RMS-BACKEND/Security/PasswordProtector.cs` | `PasswordProtector`, `PasswordVerificationStatus` | `Hash`, `VerifyDetailed`, `Verify`, `IsSuccess`, `RequiresRehash`, `IsUnsupportedEncodedHashFormat`, `IsMalformedIdentityV2Candidate`, `IsValidIdentityV2Hash`, `IdentityV3UsesLegacyPrf` | Added `PasswordVerificationStatus` enum, Identity V3/V2/HMAC-SHA256 rehash detection, unconditional fail-closed `AQAAAA*`, malformed V2 detection, structural unsupported-format detection, and constant-time legacy plaintext compatibility. | `bc01300`, `effe3b9`, `99f62dd` | `InitialAdminProvisionerTests`, `PasswordLifecycleTests`, `LegacyPasswordMigrationUnitTests`, `LegacyPasswordMigrationIntegrationTests` |
| SEC-2, SEC-4 (M-2) | `RMS-BACKEND/Controllers/AuthController.cs` | `AuthController` | `Login`, `TryApplyPasswordChange`, `ChangePassword` | Verified current password via `PasswordProtector.Verify`; hashed new password via `PasswordProtector.Hash`; coordinated `Login` (`AuthenticateAndIssueSessionAsync`) and `ChangePassword` under shared `UPDLOCK, HOLDLOCK` (`Employees` → `AuthSessions`). | `03c2e0f`, `99f62dd` | `PasswordLifecycleTests`, `AuthorizationTests`, `LegacyPasswordMigrationIntegrationTests` |
| SEC-3, SEC-4 (M-2) | `RMS-BACKEND/Repositories/EmployeeRepository.cs` | `EmployeeRepository`, `IEmployeeRepository` | `LockEmployeeCredentialRowAsync`, `ExecuteConditionalPasswordUpdateAsync`, `AuthenticateAsync`, `AuthenticateAndIssueSessionAsync`, `AuthenticateCoreAsync` | Implemented opportunistic rehash-on-success, atomic `COLLATE Latin1_General_BIN2` + `DATALENGTH` conditional update, `UPDLOCK, HOLDLOCK` row coordination, shared DbContext enforcement, atomic session issuance before commit, and fail-closed credential-free error logging. | `effe3b9`, `99f62dd` | `PasswordStorageTests`, `AuthorizationTests`, `LegacyPasswordMigrationIntegrationTests` |
| SEC-4 (M-2) | `RMS-BACKEND/Security/SessionService.cs` | `SessionService` | `Context` | Exposed `internal ApplicationDbContext Context` for runtime same-DbContext verification. | `99f62dd` | `LegacyPasswordMigrationIntegrationTests` |
| INFRA-1..6 | `RMS-BACKEND/Data/RmsMigrationRunner.cs`, `RmsSchemaVerifier.cs`, `RmsSchemaVerificationCli.cs`, `ApplicationDbContext.cs`, `Program.cs`, `Data/Migrations/*` | EF Data & CLI | `RunAsync`, `VerifyBaselineAsync`, `VerifyConvergedAsync`, `RunWithContextAsync`, `InitialRmsSchema`, `ConvergeRmsSchema` | Added baseline/convergence migrations (non-reversible `Down`), adoption gate, read-only schema verifier + CLI, and CLI flag routing without startup auto-migration. | `701cf34`..`3a6ac4e` | `RmsMigrationRunnerTests`, `RmsSchemaVerifierTests`, `RmsSchemaVerificationCliTests`, `RmsSchemaConvergenceTests` (2 of 3 run here) |
| INFRA-7..12 | `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md`, `RMS-BACKEND/Database/MIGRATIONS.md` | Operational Docs | Stages A–L, Recovery, `RMS-FP-v2`, `RMS-BAK-v1` | Hardened offline adoption runbook, recovery identity/parity checks, collation fix, ingress probes, and launch-profile target guards. | `c1512a8`..`b148051` | Static audit & PowerShell synthetic validation (pre-handoff) |
| M-1, TESTS | `RMS-BACKEND.Tests/IsolatedRmsDatabaseFixture.cs`, `SixBugsRemediationIntegrationTests.cs`, `InitialAdminProvisionerTests.cs`, `PasswordLifecycleTests.cs`, `AuthorizationTests.cs`, `LegacyPasswordMigrationUnitTests.cs`, `LegacyPasswordMigrationIntegrationTests.cs`, `Rms*Tests.cs` | Test Suites | All fixtures & tests | Isolated all SQL tests to disposable `RMS_EF_Test_*` databases; added full unit and deterministic concurrency integration coverage; fixed M-1 `AuthorizationTests` test path. | `c6fa5f9`..`99f62dd` | Executed in Phase 4 (Section 6) |

---

## 6. Test Evidence

All build and test results below were executed on branch `team/rms-ready-for-review` (`99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b`) using Release builds, strictly distinguishing each evidence tier.

### 6.1 Build Validation (Executed)

| Target | Command | Exit Code | Warnings | Errors | Duration |
|---|---|---:|---:|---:|---:|
| Backend Solution (`RMS-BACKEND` + `RMS-BACKEND.Tests`) | `dotnet build RMS-BACKEND.slnx -c Release --nologo` | `0` | `0` | `0` | `9.37 s` |
| Frontend Production Bundle (`FrontEnd/`) | `npm run build` (`vite build`) | `0` | `0` | `0` | `6.79 s` |

### 6.2 DB-Free Unit Tests (Executed — 0 Databases Created)

| Tier | Suite / Classes | Passed / Total | Failed | Skipped | Exit Code | DB Activity |
|---|---|---:|---:|---:|---:|---|
| **Backend DB-Free Unit Tests** (`dotnet test -c Release --no-build`) | `DemoDataSeederTests`, `DtoValidationTests`, `InitialAdminProvisionerTests`, `LeavePolicyTests`, `LegacyPasswordMigrationUnitTests`, `ManagerDecisionTests`, `PasswordLifecycleTests` | **123 / 123** | 0 | 0 | `0` | **0 databases created** (verified via read-only `master` snapshot) |
| **Frontend DB-Free Unit Tests** (`npm test` / `node --test src/**/*.test.js`) | `paged.test.js`, `requestService.test.js`, `dateOnly.test.js`, `dateRange.test.js`, `exportCsv.test.js`, `status.test.js` | **13 / 13** | 0 | 0 | `0` | **None** (Node.js only) |

### 6.3 Disposable-Database Integration Tests (Executed on `RMS_EF_Test_*` Only)

Every test class was audited before execution to verify strict `RMS_EF_Test_*` isolation (never `RMS`, never `.bak`).

| Executed Test Classes (15 full classes + 2 non-`.bak` methods of `RmsSchemaConvergenceTests`) | Passed / Total | Failed | Skipped | Exit Code | Duration |
|---|---:|---:|---:|---:|---:|
| `AuthorizationTests`, `DatabaseConstraintTests`, `EmployeeLifecycleTests`, `IdentifierAllocationTests`, `LeaveBalanceApiTests`, `LeaveBalanceBehaviorTests`, `LegacyPasswordMigrationIntegrationTests`, `LoginAttemptGuardTests`, `PasswordStorageTests`, `SchemaCompatibilityTests`, `SixBugsRemediationIntegrationTests`, `TransactionValidationTests`, `RmsMigrationRunnerTests`, `RmsSchemaVerifierTests`, `RmsSchemaVerificationCliTests`, `RmsSchemaConvergenceTests` (`Convergence_handles_missing_approved_index_and_preexisting_approved_index_idempotently`, `Convergence_Down_throws_NotSupportedException_and_preserves_baseline_objects`) | **174 / 174** | 0 | 0 | `0` | `31 s` |

- **Disposable Databases Observed During Run (18 total, all `RMS_EF_Test_*` and `!= RMS`):**
  `RMS_EF_Test_Suite_20261201173445_3808a7d1`, `RMS_EF_Test_DemoSeed_20261201173452_39a64c94`, `RMS_EF_Test_CliReadOnly_20261201173445_ea2e6b78`, `RMS_EF_Test_CliFail_20261201173500_ae010603`, `RMS_EF_Test_Conv_MixedIdx_20261201173445_f93ef123`, `RMS_EF_Test_ConvDown_20261201173446_b55e02b5`, `RMS_EF_Test_DownGuard_20261201173459_f22a9e55`, `RMS_EF_Test_Run_CaseA_20261201173445_ec5b5789`, `RMS_EF_Test_Run_CaseB_20261201173448_f07d3c8b`, `RMS_EF_Test_Run_CaseC_20261201173500_2fdce453`, `RMS_EF_Test_Run_CaseD_20261201173447_326d4a8d`, `RMS_EF_Test_Run_UnexpObj_20261201173450_52971eec` (×5), `RMS_EF_Test_VerEmpty_20261201173449_ddf97fa2`, `RMS_EF_Test_Verifier_20261201173445_a7e9f586`.
- **Cleanup Verification:** Post-run read-only `master.sys.databases` check confirmed **0 leaked databases** from this run (`3/3` pre-existing `20261125` databases preserved untouched).

### 6.4 Excluded / Historical / Unverified Evidence Tiers

| Tier | Item | Status | Notes |
|---|---|---|---|
| **Excluded Test (`NOT EXECUTED` in this run)** | `RmsSchemaConvergenceTests.Fresh_and_restored_legacy_databases_converge_to_identical_schema_and_preserve_all_data` | **NOT EXECUTED** | Restores historical backup `outputs/RMS_pre_ef_baseline_20261125_225528.bak`; intentionally skipped under the handoff restriction prohibiting use of historical `.bak` files. Previously verified in commit `c4a1f7a` (historical evidence only). |
| **Static & Source-Level Checks** | Security audits of `PasswordProtector`, `EmployeeRepository`, `AuthController`, `LIVE_ADOPTION_RUNBOOK.md` | **Static inspection only** | Not runtime tests; documented separately from executed tests. |
| **Live Production / Original `RMS` Database** | `(localdb)\MSSQLLocalDB` / `RMS` | **NOT VERIFIED / NEVER ACCESSED** | Live adoption and production account migration remain separate, unexecuted, explicitly authorized operations. |

---

## 7. Remaining Open Issues and Limitations

1. **Legacy Plaintext Fallback Remains Enabled:** `PasswordProtector.VerifyDetailed` still accepts legacy plaintext passwords so existing accounts are not locked out. Removal is **not authorized** until a separately approved aggregate production audit confirms zero active or soft-deleted plaintext rows remain.
2. **Dormant and Soft-Deleted Accounts Are Not Automatically Migrated:** Opportunistic rehash-on-success only upgrades accounts that authenticate. Dormant active accounts and soft-deleted accounts (`IsDeleted = 1`) will retain their pre-existing stored values until a separately approved offline migration/scrubbing procedure executes.
3. **Historical Backups Retain Pre-Migration Credentials:** Backup `.bak` files created prior to full migration still contain plaintext passwords and must follow secure retention/disposal controls.
4. **No HR/Admin Password-Reset Endpoint Exists:** The API currently provides initial employee creation (`POST /api/employees`) and self-service password change (`POST /api/auth/change-password`), but no HR-initiated password-reset workflow. Any future reset endpoint **must** use `EmployeeRepository.LockEmployeeCredentialRowAsync`, `ExecuteConditionalPasswordUpdateAsync`, and `AuthSessions` revocation inside one transaction.
5. **Minor Low-Severity Audit Items Open for Future Polish (from Independent Audit of `99f62dd`):**
   - `AuthController.Login` calls `LoginAttemptGuard.ClearAsync` after `AuthenticateAndIssueSessionAsync` commits; a transient `ClearAsync` failure returns `500` without disclosing the token, leaving an unreachable committed session until 8-hour expiry.
   - `AuthController.ChangePassword` guarantees rollback via `await using var transaction`, but lacks a uniform structured credential-free error-logging `try/catch` and `HttpContext.RequestAborted` cancellation propagation.
   - `AuthenticateAndIssueSessionAsync` does not explicitly reject an already-open outer transaction (safe today because `AuthController.Login` is its only caller).
   - Purely alphanumeric truncated Identity V2 strings (without `+`, `/`, or `=`, length `!= 68`) remain indistinguishable from long alphanumeric plaintext passwords until plaintext fallback is retired.
6. **Excluded `.bak` Convergence Test:** `RmsSchemaConvergenceTests.Fresh_and_restored_legacy_databases_converge_to_identical_schema_and_preserve_all_data` was **not** re-executed during this handoff validation because it uses a historical `.bak` file.
7. **Live `RMS` Database Adoption Not Performed:** `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` has not been executed against the original `RMS` database.

---

## 8. Git and Release Provenance

- **Handoff Branch:** `team/rms-ready-for-review` (created from `99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b`)
- **Consolidated Commit Chain (verified via `git merge-base --is-ancestor`):**
  - `b91153297fa174e293c6bb704e7b3224e91ddeaf` — Six business-logic bug fixes
  - `701cf3456c0f04c1f75fee9c52ed0445e96dce16` — Initial EF Core baseline, runner, and schema verifier
  - `c6fa5f9aee4f4dad945c00bba1c898a19b84dc1d` — Disposable `RMS_EF_Test_*` fixture isolation & six-bug integration tests
  - `d85208af7a695df591891a46bbbe25b1dc52fd85` — Idempotent convergence migration
  - `3a6ac4e57c7bd61580fd3cae706e2e4f7b02b2c7` — Read-only `--verify-converged-schema` CLI
  - `b14805185636af38947593bd4595c84fb23ea759` — Final `codex/rms-schema-convergence` HEAD (unchanged)
  - `bc01300f0622e4984a87f13423135bd144a02a65` — `security/initial-hr-password-hashing` (unchanged)
  - `03c2e0f8bb16430711f0266f1ec9f293501a25a8` — Password lifecycle write-path hashing (`ChangePassword` & `CreateEmployee`)
  - `bb768bf2c9c5b853b8c0afa96ee0aa4ef83dae59` — `security/password-lifecycle-hardening` (unchanged)
  - `effe3b930af1752a6e9473d9ea2576267226e348` — `security/legacy-password-migration` (unchanged)
  - `99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b` — `security/password-session-race-hardening` (unchanged)
- **Working Tree:** Clean (documentation-only commit added on `team/rms-ready-for-review`; no push or merge performed).

---

## 9. Team Developer Handoff

- **Branch to Review:** `team/rms-ready-for-review` (see companion guide [RMS_TEAM_HANDOFF.md](RMS_TEAM_HANDOFF.md)).
- **Required Tooling (from project files & verified environment):**
  - Backend: `.NET 10.0` SDK (`TargetFramework: net10.0` in `RMS-BACKEND.csproj` and `RMS-BACKEND.Tests.csproj`; verified with SDK `10.0.403`; no `global.json` pinned).
  - Frontend: Node.js + npm (`FrontEnd/package.json`: React `19.2`, Vite `7.2+`, ESLint `9.39+`; verified with Node `v24.22.1`, npm `11.19.1`).
  - SQL Server LocalDB (`(localdb)\MSSQLLocalDB`) required **only** for disposable-database integration tests.
- **Build Commands:**
  - Backend: `dotnet build RMS-BACKEND.slnx -c Release`
  - Frontend: `cd FrontEnd && npm install && npm run build`
- **Safe Test Execution:**
  - **DB-Free Backend Tests (no LocalDB required):** filter to `DemoDataSeederTests | DtoValidationTests | InitialAdminProvisionerTests | LeavePolicyTests | LegacyPasswordMigrationUnitTests | ManagerDecisionTests | PasswordLifecycleTests`.
  - **DB-Free Frontend Tests:** `cd FrontEnd && npm test`.
  - **Disposable-DB Integration Tests (LocalDB required):** uses `IsolatedRmsDatabaseFixture`, which enforces prefix `RMS_EF_Test_`, refuses `RMS`, migrates a fresh empty database, overrides `ConnectionStrings:DefaultConnection` in-memory for `WebApplicationFactory<Program>`, and drops only the database it created on teardown. Exclude `Fresh_and_restored_legacy_databases_converge_to_identical_schema_and_preserve_all_data` whenever historical `.bak` files must not be touched.
- **Local Configuration (No Secrets Committed):**
  - Backend reads `RMS-BACKEND/appsettings.json`, `RMS-BACKEND/appsettings.Development.json`, .NET User Secrets, environment variables (`ConnectionStrings__DefaultConnection`, `Cors__AllowedOrigins__*`), and `RMS-BACKEND/Properties/launchSettings.json` (`http` on `5190`, `https` on `7167`/`5190`). Configure target database connections locally via User Secrets or environment variables—never commit real credentials or production connection strings.
  - Frontend reads Vite environment variables (`FrontEnd/.env`, `FrontEnd/.env.development`) for the backend API base URL.
- **Critical Safety Restrictions:**
  - Never run `dotnet ef`, `--apply-migrations`, `--adopt-existing-baseline`, `--provision-initial-hr`, or `--seed-demo-data` against an unbacked-up or production `RMS` database.
  - Never execute `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` without separate operational authorization.
  - Never remove legacy plaintext fallback until the retirement gate is formally audited and approved.
