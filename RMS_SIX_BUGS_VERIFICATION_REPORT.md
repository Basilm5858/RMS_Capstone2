# RMS — Independent Bug Fix Verification & Code Audit Report

**Audit Date:** 2026-11-26  
**Scope:** Independent, read-only code-level and runtime test verification of six previously identified RMS bugs.  
**Constraint Compliance:** No source code, migrations, tests, or dependencies were modified during this audit.

---

## 1. Executive Summary

An independent code audit, live LocalDB schema inspection, and automated test execution were performed against the current RMS repository (`RMS-BACKEND`, `RMS-BACKEND.Tests`, `FrontEnd`, and `database-setup.sql`).

**Key Findings:**

- **None of the six bugs currently qualify as `FIXED & VERIFIED`.** While core code fixes have been written in the working tree for all six areas, **all changes remain uncommitted** on top of `HEAD` (`714e169`), critical runtime integration tests for the six bugs are either missing or blocked by broken test-database fixtures, and **two concrete regressions** were identified.
- **Automated Test Suite Execution:**
  - **Backend (`dotnet test`):** **138 total — 108 Passed, 30 Failed.** All 30 failures occur because legacy integration tests hardcode `EmployeeId = 2` (which does not exist in the current LocalDB `RMS` database), hardcode `TransactionId = 1`, or assume `EmployeeId = 4` reports to `EmployeeId = 1` (it currently reports to `Id = 3`). As a result, 11 integration tests in `TransactionValidationTests` did not execute past session creation.
  - **Frontend (`npm test`):** **13 total — 13 Passed, 0 Failed.**
- **Critical Regressions Identified:**
  1. **Bug 5 (`TransactionRequestValidator.cs:61`):** Passing `yearEnd` (`Dec 31`) instead of `segmentEnd` to `LeaveBalanceService.GetLeaveBalanceAsync` bypasses the 6-month probation guard (allowing newly hired probation employees to submit paid Annual Leave) and allows tenured employees to spend full year-end accrual on January 1 despite `LeaveBalanceService` calculating YTD monthly accrual.
  2. **Bug 2 (`DemoDataSeeder.cs:35, 37, 146`):** Blocking `TransactionTypesID == 4` (Bonus Leave) inside `TransactionRequestValidator.ValidateAsync` breaks `dotnet run -- --seed-demo-data`, which still attempts to seed two pending Bonus Leave transactions through `ITransactionService.CreateTransactionAsync`.
- **Policy / Scope Gaps vs. Audit Criteria:**
  - RMS does **not** currently implement separate `Regular` vs. `Casual` paid balances, `AdditionalRegularLeave` / `AdditionalCasualLeave` types, `QuarterDay` (`0.25`), or any authorized HR/Board administrative leave-grant API endpoint. Bonus Leave (`Id = 4`) is now blocked on Create, Update, and Approve with no administrative grant replacement.

---

## 2. Git and Project State

### 2.1 Active Branch & Commit History

- **Active Branch:** `codex/rms-password-remediation` tracking `origin/codex/rms-password-remediation`
- **HEAD Commit:** `714e169` — `"tt"` (adds `DemoDataSeeder`, `PasswordProtector`, `LeaveBalanceApiTests`, etc.)
- **Previous Relevant Commits:**
  - `cc64614` — `"Record shared test password refresh without password hashing"`
  - `6abdc5b` — `"Record GitHub publication and open RMS risks"`
  - `59d4707` — `"Document RMS validation and keep password policy explicit"`
- **Main Branch:** `main` at `61379a3` (`"Update verification counts and test evidence"`)

> **Important:** **Zero Git commits** contain the fixes for the six audited bugs. Every modification related to the six bugs exists exclusively as **uncommitted working-tree changes and untracked files**.

### 2.2 Working Tree Status (`git status -sb`)

| State | Files |
|---|---|
| **Modified (16 tracked files)** | `RMS-BACKEND/Controllers/EmployeesController.cs`, `RMS-BACKEND/Data/ApplicationDbContext.cs`, `RMS-BACKEND/Database/MIGRATIONS.md`, `RMS-BACKEND/Models/Transaction.cs`, `RMS-BACKEND/Program.cs`, `RMS-BACKEND/RMS-BACKEND.csproj`, `RMS-BACKEND/Services/LeaveBalanceService.cs`, `RMS-BACKEND/Services/LeaveCalculationService.cs`, `RMS-BACKEND/Services/RequestStateMachineService.cs`, `RMS-BACKEND/Services/TransactionRequestValidator.cs`, `RMS-BACKEND/Services/TransactionService.cs`, `database-setup.sql`, `RMS-BACKEND.Tests/LeaveBalanceApiTests.cs`, `RMS-BACKEND.Tests/ManagerDecisionTests.cs`, `RMS-BACKEND.Tests/SchemaCompatibilityTests.cs`, `RMS-BACKEND.Tests/TransactionValidationTests.cs` |
| **Untracked (new files)** | `RMS-BACKEND/Database/010_leave_policy_and_response_message.sql`, `RMS-BACKEND/Database/EF_BASELINE_VALIDATION_REPORT_20261125.md`, `RMS-BACKEND/Data/RmsMigrationRunner.cs`, `RMS-BACKEND/Data/RmsSchemaVerifier.cs`, `RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs` (+ `.Designer.cs` + `ApplicationDbContextModelSnapshot.cs`), `RMS-BACKEND.Tests/LeavePolicyTests.cs`, `RMS-BACKEND.Tests/RmsMigrationRunnerTests.cs` |
| **Frontend (`FrontEnd/`)** | **No uncommitted changes.** All frontend files remain at `714e169`. |

### 2.3 Live LocalDB (`(localdb)\MSSQLLocalDB` / `RMS`) State (Read-Only Inspection)

Verified directly via `sqlcmd`:
- **`dbo.Transactions.ResponseMessage`:** `nvarchar`, `max_length = 2000` bytes (`NVARCHAR(1000)` — script `010_leave_policy_and_response_message.sql` is applied).
- **`dbo.TransactionTypes`:**
  - `1` = `Sick Leave` (`Unit = 1.00`, `Sign = 0`)
  - `2` = `Annual Leave` (`Unit = 1.00`, `Sign = -1`)
  - `3` = `Half Day` (`Unit = 0.50`, `Sign = -1`)
  - `4` = `Bonus Leave` (`Unit = 1.00`, `Sign = 1`)
  - `5` = `Unpaid Leave` (`Unit = 1.00`, `Sign = 0`)
- **`dbo.__EFMigrationsHistory`:** **Does not exist** on the live `RMS` database (EF baseline adoption has not been run against live `RMS`; only tested on disposable `RMS_EF_Test_*` databases per `EF_BASELINE_VALIDATION_REPORT_20261125.md`).
- **`dbo.Employees`:** 8 rows with IDs `1, 3, 4, 5, 6, 7, 8, 9` (`Id = 2` is absent; `Id = 1` currently has `ManagerId = 4`, `Id = 4` has `ManagerId = 3`).

---

## 3. Detailed Analysis of All Six Bugs

---

### BUG 1 — HR Self-Approval Loophole (API Authorization)

1. **Original Root Cause:**  
   `RequestStateMachineService.CanApprove` and `CanReject` previously accepted `(currentStatusId, userRole, userDepartmentId, requestOwnerManagerId, approverId)` without `requestOwnerId`, returning `!IsFinalStatus(currentStatusId)` unconditionally for `"HR"` and `"Board"`. Thus an HR user could approve or reject their own leave request directly via `POST /api/transactions/{id}/approve` or `/reject`.

2. **Actual Current Implementation:**  
   - [`RequestStateMachineService.cs`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/RequestStateMachineService.cs#L77-L114): Both `CanApprove` (line 79) and `CanReject` (line 100) now accept `int requestOwnerId` and enforce `if (requestOwnerId == approverId) return false;` before any role check (`HR`, `Board`, `Manager`).
   - [`TransactionService.cs`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L205-L253): `ApproveTransactionAsync` (lines 205–206) and `RejectTransactionAsync` (lines 250–251) pass `transaction.EmployeeId` and `approverId`/`rejecterId` into `_stateMachine.CanApprove`/`CanReject`, throwing `UnauthorizedAccessException`.
   - [`TransactionsController.cs`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Controllers/TransactionsController.cs#L147-L182): Both `/approve` (line 157) and `/reject` (line 177) catch `UnauthorizedAccessException` and return HTTP `403 Forbid()`.
   - **Administrative leave grants:** No administrative leave-grant endpoint exists in the backend. Self-requesting Bonus Leave (`Id = 4`) is blocked at `TransactionRequestValidator.cs:24-25` and `TransactionService.cs:192-193`.

3. **Exact Modified File Paths & Line Numbers:**
   - [RequestStateMachineService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/RequestStateMachineService.cs#L32-L33) (interface), [#L77-L80](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/RequestStateMachineService.cs#L77-L80) (`CanApprove`), [#L98-L101](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/RequestStateMachineService.cs#L98-L101) (`CanReject`)
   - [TransactionService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L205-L206), [#L250-L251](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L250-L251)
   - [ManagerDecisionTests.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND.Tests/ManagerDecisionTests.cs#L10-L31)

4. **Relevant Git Commits:**  
   None — uncommitted working-tree diff on top of `714e169`.

5. **Related Automated Tests (Coverage vs. Required Scenarios):**
   - `ManagerDecisionTests.Organization_approvers_cannot_approve_or_reject_their_own_request` (`"HR"`, `"Board"`): **Unit test only** (tests `RequestStateMachineService` directly, not HTTP endpoints).
   - `ManagerDecisionTests.Manager_may_decide_only_for_direct_reports_and_never_themself`: **Unit test only** (includes `requestOwnerId == approverId == 4`).
   - `LeaveBalanceApiTests.Manager_then_HR_final_approval_refreshes_the_employee_balance_API_once` & `LeaveBalanceBehaviorTests.Final_approval_immediately_reduces_balance_once...`: Covers Required Test #3 (HR approving another employee's request).
   - **Missing Required Tests:**
     - Required Test #1 (HR direct API `POST /api/transactions/{id}/approve` on own request -> `403`): **Not implemented / not executed.**
     - Required Test #2 (HR direct API `POST /api/transactions/{id}/reject` on own request -> `403`): **Not implemented / not executed.**
     - Required Test #4 & #5 (HR authorized administrative leave grant & unauthorized self-grant): **N/A — no administrative grant endpoint exists.**

6. **Actual Test Execution Results:**
   - `ManagerDecisionTests` (all 6 cases): **PASSED**
   - `LeaveBalanceApiTests.Manager_then_HR_final_approval_refreshes_the_employee_balance_API_once`: **PASSED**
   - `LeaveBalanceBehaviorTests.Final_approval_immediately_reduces_balance_once...`: **PASSED**
   - `TransactionValidationTests.Hr_approval_records_actor_and_transition_in_database`: **FAILED** (`FK_AuthSessions_Employees` due to missing `EmployeeId = 2`).

7. **Remaining Edge Cases:**
   - No end-to-end HTTP test exercises `TransactionsController.ApproveTransaction` / `RejectTransaction` for HR self-approval/self-rejection (including `PendingHR` status).
   - No administrative leave-grant feature exists, so authorized HR grants cannot be performed or audited.

8. **Final Verdict:**  
   **`FIXED BUT NOT FULLY VERIFIED`**  
   *(Core server-side self-approval/self-rejection prevention is implemented accurately for HR, Board, and Manager and covered by unit tests, while HR approving another employee passed at the API level; however, direct API-level integration tests for HR self-approve and self-reject were not written or executed, and administrative leave-grant scenarios are unimplemented.)*

---

### BUG 2 — Unpaid Leave & Bonus Leave Policy Bugs

1. **Original Root Cause:**
   - `dbo.TransactionTypes` seeded `Unpaid Leave (Id = 5)` with `Sign = -1`, causing `LeaveBalanceService` to deduct Unpaid Leave from Annual Leave balance and `TransactionRequestValidator` to reject Unpaid Leave when an employee had zero Annual Leave balance.
   - `Bonus Leave (Id = 4)` had `Sign = +1`, and `TransactionRequestValidator` exited early on `type.Sign >= 0`, allowing any non-Board employee to submit Bonus Leave requests via `POST /api/transactions` to inflate their own balance.

2. **Actual Current Implementation:**
   - **Unpaid Leave:**
     - `Sign` updated from `-1` to `0` in [`database-setup.sql:121`](file:///c:/Users/basil/Downloads/RMS/RMS/database-setup.sql#L121), [`010_leave_policy_and_response_message.sql:12`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Database/010_leave_policy_and_response_message.sql#L12), [`20261125205907_InitialRmsSchema.cs:353`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs#L353), and verified live in LocalDB `RMS`.
     - [`LeaveCalculationService.cs:20-32`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveCalculationService.cs#L20-L32) separates `CalculateLeaveDays` (calendar days × `Unit`) from `CalculateBalanceImpact` (`CalculateLeaveDays × Sign`).
     - [`LeaveBalanceService.cs:107`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveBalanceService.cs#L107) uses `CalculateBalanceImpact`, so Unpaid Leave (`Sign = 0`) does not deduct from paid leave balance.
     - [`TransactionRequestValidator.cs:51`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionRequestValidator.cs#L51) skips balance/probation checks when `type.Sign >= 0`, allowing zero-balance and probation employees to submit Unpaid Leave.
     - [`TransactionService.cs:355`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L355) populates `CalculatedDays` via `CalculateLeaveDays`, so Unpaid Leave appears with actual days in tables and CSV export ([`exportCsv.js:15`](file:///c:/Users/basil/Downloads/RMS/RMS/FrontEnd/src/utils/exportCsv.js#L15)). **However, [`Dashboard.jsx:133-138`](file:///c:/Users/basil/Downloads/RMS/RMS/FrontEnd/src/pages/Dashboard.jsx#L133-L138) only aggregates `annual`, `casual`, and `sick` — Unpaid Leave is still invisible in Dashboard KPIs/charts.**
   - **Bonus / Additional Leave:**
     - [`TransactionRequestValidator.cs:24-25`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionRequestValidator.cs#L24-L25) rejects `type.Id == 4` on both **Create** and **Update** (`ArgumentException("Bonus leave must be granted through an authorized HR workflow and cannot be self-requested")`).
     - [`TransactionService.cs:192-193`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L192-L193) additionally rejects `ApproveTransactionAsync` when `transaction.TransactionTypesID == 4`.
     - **Missing Functionality:** There is **no** HR/Board administrative leave-grant API endpoint, **no** `AdditionalRegularLeave` / `AdditionalCasualLeave` types, **no** Regular vs. Casual balance split, and **no** grant audit mechanism. As a result, Bonus Leave cannot be granted through the application by *anyone* (including HR/Board).
     - **Regression:** [`DemoDataSeeder.cs:35, 37, 146-150`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Security/DemoDataSeeder.cs#L35-L37) still attempts to seed two pending Bonus Leave (`TypeId = 4`) requests via `ITransactionService.CreateTransactionAsync`, which now throws `ArgumentException` on a fresh database.

3. **Exact Modified File Paths & Line Numbers:**
   - [database-setup.sql](file:///c:/Users/basil/Downloads/RMS/RMS/database-setup.sql#L121)
   - [010_leave_policy_and_response_message.sql](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Database/010_leave_policy_and_response_message.sql#L12-L14)
   - [20261125205907_InitialRmsSchema.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs#L353)
   - [RmsSchemaVerifier.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/RmsSchemaVerifier.cs#L34)
   - [LeaveCalculationService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveCalculationService.cs#L20-L32)
   - [LeaveBalanceService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveBalanceService.cs#L107)
   - [TransactionRequestValidator.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionRequestValidator.cs#L24-L25)
   - [TransactionService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L192-L193)
   - [LeavePolicyTests.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND.Tests/LeavePolicyTests.cs#L20-L29)
   - [TransactionValidationTests.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND.Tests/TransactionValidationTests.cs#L101), [#L137](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND.Tests/TransactionValidationTests.cs#L137)

4. **Relevant Git Commits:**  
   None — uncommitted working-tree diff on top of `714e169`.

5. **Related Automated Tests:**
   - `LeavePolicyTests.Unpaid_leave_has_visible_days_but_no_paid_balance_impact`: Unit test only.
   - `SchemaCompatibilityTests.All_entity_sets_are_queryable_from_authorized_RMS_schema`: Verifies DB `Id=5, Sign=0`.
   - `LeaveBalanceBehaviorTests.Approved_request_reserves_all_signed_days_in_selected_year_when_final` (type `4` row inserted directly via EF): Still passes (`+1.0` balance change).
   - **Missing Required Tests (0 of 8 required runtime scenarios executed):**
     1. Unpaid Leave with zero Regular balance — **not tested**
     2. Unpaid Leave during probation — **not tested**
     3. Paid balance unchanged after Unpaid Leave approval (`LeaveBalanceService`) — **not tested**
     4–5. Direct API rejection of Bonus/Additional leave on Create & Update — **not tested**
     6–8. Authorized HR Regular/Casual additional leave grants, balances, and audit records — **feature not implemented**

6. **Actual Test Execution Results:**
   - `LeavePolicyTests.Unpaid_leave_has_visible_days_but_no_paid_balance_impact`: **PASSED**
   - `SchemaCompatibilityTests`: **PASSED**
   - `TransactionValidationTests` (updated lines 101 & 137 from type `4` to type `5`): **FAILED** (`FK_AuthSessions_Employees` due to missing `EmployeeId = 2`).

7. **Remaining Edge Cases:**
   - **Regression:** `DemoDataSeeder.RunAsync` crashes when creating missing pending Bonus Leave (`TypeId = 4`) demo rows.
   - **Missing HR Grant Workflow:** Even authorized HR/Board users have no API or UI path to grant Bonus/Additional Leave, and no Regular vs. Casual split exists.
   - **Hardcoded Type ID:** `type.Id == 4` is hardcoded in both `TransactionRequestValidator.cs:24` and `TransactionService.cs:192` rather than driven by a schema flag (e.g., `IsAdminOnly` or `Sign > 0`).
   - **Dashboard Omission:** `Dashboard.jsx` still ignores Unpaid Leave in all KPIs and charts.

8. **Final Verdict:**  
   **`PARTIALLY FIXED`** *(with regression in `DemoDataSeeder.cs`)*  
   *(Unpaid Leave neutral balance impact and blocking Bonus Leave self-requests on Create/Update/Approve are implemented in code and DB, but no authorized HR/Board grant workflow or Regular/Casual balance model exists, `DemoDataSeeder` now breaks on Type 4, Dashboard omits Unpaid Leave, and none of the 8 required integration test scenarios were executed.)*

---

### BUG 3 — Sick Leave `CalculatedDays` Always Equals Zero

1. **Original Root Cause:**  
   `LeaveCalculationService.CalculateLeaveDays` computed `(double)transactionType.Unit * transactionType.Sign * daysDifference`. Because Sick Leave (`Id = 1`) has `Sign = 0`, `CalculateLeaveDays` always returned `0`, causing `TransactionResponseDto.CalculatedDays`, request tables, CSV exports, and Dashboard Sick Leave KPIs to show `0`.

2. **Actual Current Implementation:**
   - [`LeaveCalculationService.cs:20-32`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveCalculationService.cs#L20-L32): `CalculateLeaveDays` now calculates `(double)transactionType.Unit * daysDifference` (independent of `Sign`). A new method `CalculateBalanceImpact` computes `CalculateLeaveDays(...) * transactionType.Sign`.
   - [`TransactionService.cs:354-356`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L354-L356): `MapToDto` assigns `CalculatedDays = _calculationService.CalculateLeaveDays(transaction, transaction.TransactionType)`.
   - [`LeaveBalanceService.cs:107`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveBalanceService.cs#L107): Calls `_calculationService.CalculateBalanceImpact(clipped, transaction.TransactionType)`, keeping Sick Leave (`Sign = 0`) neutral on Annual Leave balance.
   - [`Dashboard.jsx:128-136`](file:///c:/Users/basil/Downloads/RMS/RMS/FrontEnd/src/pages/Dashboard.jsx#L128-L136): Sums `Math.abs(r.calculatedDays || 0)` for `transactionTypeName` containing `'sick'`, which now receives non-zero actual days from the API.
   - [`exportCsv.js:15`](file:///c:/Users/basil/Downloads/RMS/RMS/FrontEnd/src/utils/exportCsv.js#L15): Outputs `row.calculatedDays` directly, so CSV exports now contain actual Sick Leave days.
   - **Note on `QuarterDay` (`0.25`):** No `QuarterDay` `TransactionType` exists in `database-setup.sql` or `InitialRmsSchema` (only `Sick 1.0`, `Annual 1.0`, `Half Day 0.5`, `Bonus 1.0`, `Unpaid 1.0`), though the formula `Unit × days` inherently supports `0.25` if such a type is added.

3. **Exact Modified File Paths & Line Numbers:**
   - [LeaveCalculationService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveCalculationService.cs#L7-L8), [#L18-L32](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveCalculationService.cs#L18-L32)
   - [LeaveBalanceService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveBalanceService.cs#L107)
   - [TransactionService.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L354-L356)
   - [LeavePolicyTests.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND.Tests/LeavePolicyTests.cs#L9-L18)

4. **Relevant Git Commits:**  
   None — uncommitted working-tree diff on top of `714e169`.

5. **Related Automated Tests:**
   - `LeavePolicyTests.Sick_leave_has_visible_days_but_no_paid_balance_impact`: Covers Required Test #2 (3-day Sick Leave -> `3.0`, balance impact `0`).
   - `FrontEnd/src/utils/exportCsv.test.js`: Verifies CSV uses `calculatedDays`.
   - **Missing Required Tests:**
     - Required Test #1 (1-day Sick Leave -> `1.00`): **Not tested.**
     - Required Test #3 (HalfDay -> `0.50`): **Not tested.**
     - Required Test #4 (QuarterDay -> `0.25`): **Not tested** (and no `QuarterDay` type exists in schema).
     - Required Test #5 (`LeaveBalanceService` integration test confirming Sick Leave does not deduct from paid balance): **Not tested.**
     - Required Test #6 (API/DTO/Dashboard/report integration verifying Sick Leave counts): **Not tested** (`TransactionValidationTests.Sick_leave_accepts_a_real_multipart_document` failed on missing `EmployeeId = 2` and does not assert `calculatedDays`).

6. **Actual Test Execution Results:**
   - `LeavePolicyTests.Sick_leave_has_visible_days_but_no_paid_balance_impact`: **PASSED**
   - `FrontEnd` `exportCsv.test.js`: **PASSED**
   - `TransactionValidationTests.Sick_leave_accepts_a_real_multipart_document`: **FAILED** (`FK_AuthSessions_Employees` due to missing `EmployeeId = 2`).

7. **Remaining Edge Cases:**
   - Pre-existing frontend defects in `Dashboard.jsx` remain untouched: BarChart tooltip still mislabels leave days as `"Request(s)"` (`Dashboard.jsx:154`), default `statusID: '3'` filter hides non-approved requests on load (`Dashboard.jsx:64`), and `Casual Leave` card remains permanently `0`.
   - No `QuarterDay` (`0.25`) leave type or `Casual` balance category exists in RMS.

8. **Final Verdict:**  
   **`FIXED BUT NOT FULLY VERIFIED`**  
   *(The duration vs. balance-impact separation is cleanly implemented across calculation, balance, DTO mapping, Dashboard, and CSV export, and the 3-day Sick Leave unit test passed; however, 1-day, HalfDay, `LeaveBalanceService` DB non-deduction, and API/report integration tests were not executed, and `QuarterDay` does not exist in the schema.)*

---

### BUG 4 — `ResponseMessage` SQL Truncation Crash

1. **Original Root Cause:**  
   `ApproveRejectRequestDto.ResponseMessage` (`[StringLength(1000)]`), `TransactionService` (`> 1000` check), and `RequestDecisionAudit.ResponseMessage` (`NVARCHAR(1000)`) all allowed up to 1,000 characters, while `dbo.Transactions.ResponseMessage` was `NVARCHAR(500)`. Approving or rejecting with a 501–1,000 character message passed validation and crashed SQL Server with HTTP 500 string truncation.

2. **Actual Current Implementation:**
   - **DTO Validation ([`TransactionDtos.cs:92`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/DTOs/TransactionDtos.cs#L92)):** `[StringLength(1000)]`.
   - **Service Validation ([`TransactionService.cs:185, 232`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionService.cs#L185)):** Rejects `responseMessage?.Length > 1000` with `ArgumentException` (`400 BadRequest`).
   - **Entity Model ([`Models/Transaction.cs:29-30`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Models/Transaction.cs#L29-L30)):** `[MaxLength(1000)]` added on `ResponseMessage`.
   - **SQL & EF Migrations:**
     - [`database-setup.sql:77`](file:///c:/Users/basil/Downloads/RMS/RMS/database-setup.sql#L77): `ResponseMessage NVARCHAR(1000)`.
     - [`010_leave_policy_and_response_message.sql:8-11`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Database/010_leave_policy_and_response_message.sql#L8-L11): `ALTER TABLE dbo.Transactions ALTER COLUMN ResponseMessage nvarchar(1000) NULL;` when `max_length <> 2000`.
     - [`20261125205907_InitialRmsSchema.cs:132`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs#L132): `type: "nvarchar(1000)", maxLength: 1000, nullable: true`.
     - [`RmsSchemaVerifier.cs:33`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/RmsSchemaVerifier.cs#L33): Checks `t.name=N'nvarchar' AND c.max_length=2000`.
   - **Live Database Verification:** Queried `sys.columns` on `(localdb)\MSSQLLocalDB` / `RMS`: `Transactions.ResponseMessage` is `nvarchar` with `max_length = 2000` bytes (= `NVARCHAR(1000)`).

3. **Exact Modified File Paths & Line Numbers:**
   - [Transaction.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Models/Transaction.cs#L29-L30)
   - [database-setup.sql](file:///c:/Users/basil/Downloads/RMS/RMS/database-setup.sql#L77)
   - [010_leave_policy_and_response_message.sql](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Database/010_leave_policy_and_response_message.sql#L6-L11)
   - [20261125205907_InitialRmsSchema.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/Migrations/20261125205907_InitialRmsSchema.cs#L132)
   - [RmsSchemaVerifier.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Data/RmsSchemaVerifier.cs#L33)
   - [SchemaCompatibilityTests.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND.Tests/SchemaCompatibilityTests.cs#L35)

4. **Relevant Git Commits:**  
   None — uncommitted working-tree diff on top of `714e169`.

5. **Related Automated Tests:**
   - `DtoValidationTests.Valid_boundary_inputs_and_route_owned_ids_are_accepted`: Validates 1,000-char `ResponseMessage` at DTO level.
   - `DtoValidationTests.Approval_accepts_route_owned_id_and_rejects_oversized_messages`: Validates `"Approved"` accepted and 1,001-char rejected at DTO level.
   - `SchemaCompatibilityTests.All_entity_sets_are_queryable_from_authorized_RMS_schema`: Runs `RmsSchemaVerifier.VerifyAsync(db)` verifying `nvarchar(1000)` on live LocalDB.
   - **Missing Required Runtime Persistence Tests:**
     - End-to-end DB persistence via `/approve` or `/reject` for `< 500`, `= 500`, `= 501`, and `= 1,000` characters (verifying both `Transactions` and `RequestDecisionAudit` rows): **Not implemented / not executed.**
     - HTTP API test asserting `1,001` characters returns `400 BadRequest` (not `500`): **Not implemented / not executed.**

6. **Actual Test Execution Results:**
   - `DtoValidationTests.Valid_boundary_inputs_and_route_owned_ids_are_accepted`: **PASSED**
   - `DtoValidationTests.Approval_accepts_route_owned_id_and_rejects_oversized_messages`: **PASSED**
   - `SchemaCompatibilityTests`: **PASSED**
   - `RmsMigrationRunnerTests` (6 cases): **PASSED**

7. **Remaining Edge Cases:**
   - `20261125205907_InitialRmsSchema` is a baseline creation migration (`Up()` is never run on an existing DB). Existing environments rely on manually applying `010_leave_policy_and_response_message.sql`; `dbo.__EFMigrationsHistory` has not yet been adopted on live `RMS`.
   - `Transactions.ResponseMessage` still overwrites Manager comments when HR subsequently approves/rejects (audit history retains both, though audit is not exposed via API).

8. **Final Verdict:**  
   **`FIXED BUT NOT FULLY VERIFIED`**  
   *(DTO, service, EF model, SQL scripts, EF initial migration, schema verifier, and the actual live LocalDB column are all consistently aligned at `NVARCHAR(1000)`, with DTO and schema tests passing; however, end-to-end persistence tests for 500/501/1,000-char messages and HTTP 400 validation for 1,001 chars were not written or executed.)*

---

### BUG 5 — Cross-Year & Stale-Pending Balance Validation

1. **Original Root Cause:**  
   `TransactionRequestValidator.cs:53-59` previously evaluated a cross-year request (e.g., Dec 28–Jan 4) entirely against `balances.GetLeaveBalanceAsync(employee.Id, end.Date)` (next year's Jan 4 balance) and queried pending requests with only `t.StartDate < endExclusive` (no lower bound `t.EndDate >= yearStart` and no year clipping), causing abandoned prior-year pending requests to permanently reduce current-year available balance.

2. **Actual Current Implementation:**  
   [`TransactionRequestValidator.cs:53-77`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionRequestValidator.cs#L53-L77):
   - Loops `for (var year = startDay.Year; year <= end.Date.Year; year++)` with `yearStart = Jan 1` and `yearEnd = Dec 31`.
   - Clips the proposed request to `[segmentStart, segmentEnd]` (inclusive `StartDate`/`EndDate`) and computes `requestedDays = -calculations.CalculateBalanceImpact(...)`.
   - Queries pending requests (`Pending` or `PendingHR`) overlapping the year (`t.StartDate < yearEnd.AddDays(1) && t.EndDate >= yearStart`), excluding `excludeTransactionId`.
   - Clips each pending request to `[yearStart, yearEnd]` and sums positive deductions via `CalculateBalanceImpact`.
   - **REGRESSION AT LINE 61:** Calls `var balance = await balances.GetLeaveBalanceAsync(employee.Id, yearEnd);` (`Dec 31` of `year`!) instead of `segmentEnd` (or current/as-of date).

3. **Exact Modified File Paths & Line Numbers:**
   - [TransactionRequestValidator.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/TransactionRequestValidator.cs#L53-L77)

4. **Relevant Git Commits:**  
   None — uncommitted working-tree diff on top of `714e169`.

5. **Related Automated Tests:**
   - **0 of 7 required test scenarios exist or were executed:**
     1. Request from Dec 28 to Jan 4 — **not implemented**
     2. Request entirely within December — **not implemented**
     3. Request entirely within January — **not implemented**
     4. Stale pending request from previous year not overlapping current year — **not implemented**
     5. Pending request genuinely overlapping December and January — **not implemented**
     6. First-year balance sufficient, second-year balance insufficient — **not implemented**
     7. Multi-year request validated against both annual balances — **not implemented**
   - Existing `TransactionValidationTests.Invalid_or_overlapping_or_unaffordable_request_is_rejected_without_SQL_leak` (`2026-10-15` to `2027-03-31`): **FAILED** (`FK_AuthSessions_Employees` due to missing `EmployeeId = 2`).

6. **Actual Test Execution Results:**
   - `TransactionValidationTests` unaffordable cross-year case: **FAILED** (never reached validator due to missing `EmployeeId = 2`).
   - `LeaveBalanceBehaviorTests.Approved_request_reserves_all_signed_days_in_selected_year_when_final` (only tests `LeaveBalanceService`, not `TransactionRequestValidator`): **PASSED**.

7. **Remaining Edge Cases & Regression Proof:**
   - **CRITICAL REGRESSION — Probation Bypass (`TransactionRequestValidator.cs:61`):**  
     In [`LeaveBalanceService.cs:92-97`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Services/LeaveBalanceService.cs#L92-L97), `earnedMonths = Math.Min(calculationDate.Month, Math.Max(0, monthsOfService - 6))`. When `TransactionRequestValidator` passes `yearEnd` (`2026-12-31`):
     - An employee hired `2026-03-01` (Level B, `2.0 days/month`) is in **probation** (`IsInProbation = true`, `LeaveBalance = 0`) on `2026-04-10`.
     - If they request Annual Leave for `2026-04-10` to `2026-04-15` (6 days), `GetLeaveBalanceAsync(id, 2026-12-31)` computes `monthsOfService = 9`, `earnedMonths = 3`, `LeaveBalance = 6.0` — **allowing a 1-month probation employee to submit 6 days of paid Annual Leave!**
   - **CRITICAL REGRESSION — Spending Full Dec 31 Accrual in January (`TransactionRequestValidator.cs:61`):**  
     A tenured Level B employee (`24 days/yr`) requesting 20 days on `2027-01-02..2027-01-21` has only accrued `2.0` days as of Jan 21 (`LeaveBalanceService`), yet `GetLeaveBalanceAsync(id, 2027-12-31)` grants `24.0` days, permitting the request and driving their displayed balance to `-18.0` for the rest of the year.
   - **Concurrency Asymmetry:** `CreateTransactionAsync` locks `RMS:EmployeeRequests:{employeeId}` (`TransactionService.cs:56`), while `UpdateTransactionAsync` only locks `RMS:RequestDecision:{transactionId}` (`TransactionService.cs:101`), allowing concurrent create + update requests for the same employee to race past balance validation.

8. **Final Verdict:**  
   **`REGRESSION INTRODUCED`**  
   *(Although cross-year segment splitting and `[yearStart, yearEnd]` pending clipping correctly fix the stale-pending and cross-year overlap bugs, evaluating every year segment against `yearEnd` (`Dec 31`) breaks 6-month probation enforcement and monthly accrual consistency, and zero cross-year validation tests exist or passed.)*

---

### BUG 6 — Reassigning Employees From Soft-Deleted Managers Returns HTTP 400

1. **Original Root Cause:**  
   `EmployeesController.UpdateEmployee` (line 215) called `UpdateManagerStatus(previousManagerId)`, which threw `ArgumentException("Manager must be an active employee")` whenever `previousManagerId` referred to a soft-deleted manager—causing HTTP `400` even when HR was trying to reassign the employee to a new active manager.

2. **Actual Current Implementation:**
   - [`EmployeesController.cs:313-325`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Controllers/EmployeesController.cs#L313-L325): `UpdateManagerStatus` changed line 317 from `throw new ArgumentException(...)` to `if (manager is null || manager.IsDeleted) return;`.
   - [`EmployeesController.cs:196-198`](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Controllers/EmployeesController.cs#L196-L198): Still validates `request.ManagerId` before saving:
     ```csharp
     if (request.ManagerId.HasValue &&
         !await _db.Employees.AnyAsync(e => e.Id == request.ManagerId && !e.IsDeleted))
         return BadRequest(new { message = "Manager must be an active employee" });
     ```
   - **Scenario Analysis:**
     - Reassigning from a soft-deleted manager (`previousManagerId`) to a new **active** manager (`request.ManagerId`) or `null`: **Works in code** (`UpdateManagerStatus(previousManagerId)` returns cleanly; new active manager is promoted).
     - Assigning an inactive/soft-deleted manager as the new manager: **Rejected with HTTP 400** (lines 196–198).
     - **Required Test #3 — Updating an employee with a soft-deleted previous manager *without changing `ManagerId`*:** **STILL RETURNS HTTP 400!** Because lines 196–198 unconditionally check `request.ManagerId.HasValue && !active`, editing unrelated fields (such as `Name` or `EmployeeLevelId`) while preserving the existing soft-deleted `ManagerId` fails with `400 Manager must be an active employee`.

3. **Exact Modified File Paths & Line Numbers:**
   - [EmployeesController.cs](file:///c:/Users/basil/Downloads/RMS/RMS/RMS-BACKEND/Controllers/EmployeesController.cs#L316-L318) (1-line change)

4. **Relevant Git Commits:**  
   None — uncommitted working-tree diff on top of `714e169`.

5. **Related Automated Tests:**
   - `EmployeeLifecycleTests.Reassigning_the_last_direct_report_demotes_the_old_manager`: Tests reassigning from an active manager to `null` (demotion).
   - `EmployeeLifecycleTests.Delete_marks_employee_inactive_without_removing_history_row`: Tests soft-delete flag.
   - **Missing Required Tests:**
     - Required Test #1 (active manager -> another active manager): **Not tested.**
     - Required Test #2 (soft-deleted manager -> active manager): **Not implemented / not executed.**
     - Required Test #3 (updating employee with soft-deleted manager without changing `ManagerId`): **Not implemented — and code returns HTTP 400.**
     - Required Test #4 (attempting to assign an inactive manager as new manager is rejected): **Not implemented / not executed.**

6. **Actual Test Execution Results:**
   - `EmployeeLifecycleTests.Reassigning_the_last_direct_report_demotes_the_old_manager`: **PASSED**
   - `EmployeeLifecycleTests.Delete_marks_employee_inactive_without_removing_history_row`: **PASSED**

7. **Remaining Edge Cases:**
   - **Required Scenario #3 returns HTTP 400:** HR cannot edit an employee's name/level/department without also changing or clearing their soft-deleted `ManagerId`.
   - **Soft-deletion does not update manager status (`EmployeesController.cs:248-264`):** `DeleteEmployee` marks an employee `IsDeleted = true` without calling `UpdateManagerStatus(deleted.ManagerId)`, leaving managers whose last active report was deleted stuck with `EmployeeRole.Manager`.
   - **`RecalculateAllManagers` (`EmployeesController.cs:271-308`):** Includes soft-deleted employees in `GetAllAsync()` and only promotes managers (never demotes managers with zero active reports).

8. **Final Verdict:**  
   **`PARTIALLY FIXED`**  
   *(Reassigning away from a soft-deleted manager to an active manager or `null` is fixed in `UpdateManagerStatus`, while assigning an inactive new manager remains rejected; however, Required Scenario #3—updating an employee without changing their soft-deleted manager—still fails with HTTP 400, `DeleteEmployee` does not maintain manager status consistency, and zero automated tests cover soft-deleted manager scenarios.)*

---

## 4. Verification Evidence

### 4.1 Live SQL Server Schema & Reference Data (`(localdb)\MSSQLLocalDB` / `RMS`)

```text
TransactionTypes:
Id | TransactionTypeName | Unit | Sign
1  | Sick Leave          | 1.00 |  0
2  | Annual Leave        | 1.00 | -1
3  | Half Day            | 0.50 | -1
4  | Bonus Leave         | 1.00 |  1
5  | Unpaid Leave        | 1.00 |  0

Transactions.ResponseMessage column:
name = ResponseMessage | type_name = nvarchar | max_length = 2000 (1000 chars)

__EFMigrationsHistory:
NO_TABLE (EF baseline not yet adopted on live RMS)

Employees present in live RMS:
Id IN (1, 3, 4, 5, 6, 7, 8, 9) — Id=2 absent; Id=1 has ManagerId=4; Id=4 has ManagerId=3
```

### 4.2 Code Symbol Verification Across Backend & Frontend

- `AdditionalRegularLeave`, `AdditionalCasualLeave`, `QuarterDay`: **0 matches** across entire codebase (`RMS-BACKEND/` and `FrontEnd/src/`).
- `CalculateLeaveDays`: Called by `TransactionService.MapToDto` (`TransactionService.cs:355`) and `CalculateBalanceImpact` (`LeaveCalculationService.cs:32`).
- `CalculateBalanceImpact`: Called by `LeaveBalanceService.BuildBalance` (`LeaveBalanceService.cs:107`) and `TransactionRequestValidator.ValidateAsync` (`TransactionRequestValidator.cs:59, 72`).
- `CanApprove` / `CanReject`: Both enforce `requestOwnerId == approverId` at `RequestStateMachineService.cs:79, 100` and are invoked with `transaction.EmployeeId` at `TransactionService.cs:205-206, 250-251`.

---

## 5. Test Results

### 5.1 Backend Test Suite (`dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj --verbosity normal`)

- **Total:** `138` | **Passed:** `108` | **Failed:** `30` | **Skipped:** `0`

| Test Class | Passed | Failed | Notes / Root Cause of Failures |
|---|---:|---:|---|
| `DtoValidationTests` | 23 | 0 | All DTO validation checks pass (including 1,000-char valid / 1,001-char invalid `ResponseMessage`). |
| `ManagerDecisionTests` | 6 | 0 | Unit tests for `CanApprove` / `CanReject` self-decision guard pass. |
| `LeavePolicyTests` | 2 | 0 | Unit tests for 3-day Sick Leave and 2-day Unpaid Leave pass. |
| `RmsMigrationRunnerTests` | 6 | 0 | LocalDev target guards & disposable DB opt-in guards pass. |
| `SchemaCompatibilityTests` | 1 | 0 | Live `RMS` schema passes `RmsSchemaVerifier.VerifyAsync(db)` (verifying `nvarchar(1000)` and Unpaid `Sign=0`). |
| `DemoDataSeederTests` | 10 | 0 | Unit tests only — **never invokes `RunAsync` against DB**, so it did not catch the Type 4 Bonus Leave regression! |
| `EmployeeLifecycleTests` | 2 | 0 | Soft-delete and active-manager-to-null demotion pass. |
| `LeaveBalanceApiTests` | 1 | 0 | Manager + HR approval balance refresh passes (uses isolated synthetic employee IDs `2000000201`/`2000000202`). |
| `LeaveBalanceBehaviorTests` | 6 | 0 | Uses `EmployeeId = 4` (exists in live DB) — all pass. |
| `IdentifierAllocationTests` | 1 | 0 | Passes. |
| `LoginAttemptGuardTests` | 4 | 0 | Passes. |
| `PasswordStorageTests` | 0 | **1** | `Employee_repository_accepts_plaintext_and_rejects_wrong_secret` fails (`SingleAsync` on missing `Id = 2`). |
| `DatabaseConstraintTests` | 2 | **11** | 11 cases fail because test SQL updates `Id = 2` (0 rows affected -> no `SqlException`) or `Transactions.Id = 1` or inserts for `EmployeeId = 2` (FK error). |
| `TransactionValidationTests` | 6 | **11** | All 11 integration tests issuing sessions for `EmployeeId = 2` fail with `FK_AuthSessions_Employees` conflict before testing any API logic. |
| `AuthorizationTests` | 38 | **7** | 6 tests fail due to missing `EmployeeId = 2`; 1 test (`Manager_cycle_is_a_validation_error_not_a_server_error`) fails (`Expected BadRequest, Actual OK`) because `Employee 4` reports to `3` rather than `1` in the demo DB (and mutated `Employee 1`'s `ManagerId` to `4`). |

### 5.2 Frontend Test Suite (`npm test` in `FrontEnd/`)

- **Total:** `13` | **Passed:** `13` | **Failed:** `0`
  - Covers `paged.test.js`, `requestService.test.js`, `dateOnly.test.js`, `dateRange.test.js`, `exportCsv.test.js`, and `status.test.js`. Zero component/UI tests exist.

---

## 6. Regression Findings (Phase 3 Cross-Bug & Integration Analysis)

1. **[HIGH — Confirmed Regression] Probation & Monthly Accrual Bypass in `TransactionRequestValidator.cs:61` (Bug 5 fix):**  
   Evaluating every calendar-year segment against `balances.GetLeaveBalanceAsync(employee.Id, yearEnd)` (`Dec 31`) instead of `segmentEnd` allows employees currently inside their 6-month probation window (hired earlier in the same year) to submit paid Annual Leave, and allows tenured employees to spend full Dec 31 entitlement on January 1 even though `LeaveBalanceService` calculates YTD monthly accrual.
2. **[HIGH — Confirmed Regression] `DemoDataSeeder.RunAsync` Crashes on Bonus Leave Seeds (`DemoDataSeeder.cs:35, 37, 146`) (Bug 2 fix):**  
   `DemoDataSeeder` still seeds two pending `TransactionTypesID = 4` (Bonus Leave) requests via `ITransactionService.CreateTransactionAsync`, which now unconditionally throws `ArgumentException` from `TransactionRequestValidator.cs:24-25`. Existing `DemoDataSeederTests` missed this because they do not run `CreateMissingPendingRequestsAsync`.
3. **[MEDIUM — Integration Gap] `Dashboard.jsx` Still Omits Unpaid Leave & Mislabels Units (Bugs 2 & 3 interaction):**  
   While Sick Leave now produces non-zero `CalculatedDays` for `Dashboard.jsx` and `exportCsv.js`, `Dashboard.jsx:133-138` still ignores Unpaid Leave (`Id = 5`) and Half Day (`Id = 3`), displays a permanently-zero `Casual Leave` card, defaults to `Approved`-only (`statusID: '3'`), and labels BarChart day totals as `"Requests"` (`Dashboard.jsx:154`).
4. **[MEDIUM — Concurrency Interaction] Asymmetric Locks on Create vs. Update (`TransactionService.cs:56, 101`):**  
   `CreateTransactionAsync` acquires `RMS:EmployeeRequests:{employeeId}`, whereas `UpdateTransactionAsync` only acquires `RMS:RequestDecision:{transactionId}`. Simultaneous Create + Update requests for the same employee can race past Bug 5's cross-year balance validation.
5. **[MEDIUM — Audit & Persistence Interaction] `Transactions.ResponseMessage` Overwrite:**  
   Widening `ResponseMessage` to `NVARCHAR(1000)` prevents SQL truncation crashes, and `RequestDecisionAudit` preserves both Manager and HR decisions, but `Transaction.ResponseMessage` still overwrites the Manager's message upon HR decision and no API endpoint exposes `RequestDecisionAudit`.
6. **[LOW — Test Suite Environment Drift] 30 Failing Legacy Tests & Test Mutation Side-Effect:**  
   Because the live LocalDB `RMS` database lacks `EmployeeId = 2` and has `Employee 4` reporting to `3`, 30 existing integration tests fail, and `AuthorizationTests.Manager_cycle_is_a_validation_error_not_a_server_error` unexpectedly returned `200 OK` and mutated `Employee 1`'s `ManagerId` to `4` in the live database.

---

## 7. Remaining Issues

1. **Uncommitted Work:** All 16 modified files and 9 untracked files for the six fixes and EF baseline are uncommitted in the working tree.
2. **Missing Automated Test Coverage for the Six Bugs:** Dedicated integration tests are missing for:
   - Bug 1: HTTP `403` when HR/Board calls `/approve` or `/reject` on their own request.
   - Bug 2: Unpaid Leave with 0 balance / during probation / non-deduction in `LeaveBalanceService`; API `400` rejecting Bonus Leave on Create and Update.
   - Bug 3: 1-day Sick Leave, HalfDay (`0.50`), `LeaveBalanceService` non-deduction, and API DTO `calculatedDays` assertion.
   - Bug 4: End-to-end DB persistence of 500, 501, and 1,000-char `ResponseMessage` (and HTTP `400` on 1,001 chars).
   - Bug 5: All 7 cross-year & stale-pending validator scenarios (plus probation regression test).
   - Bug 6: Soft-deleted manager reassignment, unchanged soft-deleted manager update, and rejecting inactive new manager.
3. **Unimplemented Policy Features Referenced in Verification Requirements:**
   - Authorized HR/Board administrative leave-grant endpoint & audit trail (currently Bonus Leave is completely unusable via API).
   - Separate `Regular` vs. `Casual` balances and `AdditionalRegularLeave` / `AdditionalCasualLeave` / `QuarterDay` (`0.25`) types (do not exist in schema or services).
4. **Database / EF Migration Hygiene:**
   - Live `RMS` database has not yet adopted `__EFMigrationsHistory`.
   - `ApplicationDbContext.cs:157-159` defines both `HasIndex(a => a.TransactionId)` and `HasIndex(a => new { a.TransactionId, a.OccurredUtc })`, generating a redundant index `IX_RequestDecisionAudit_TransactionId1` on fresh EF-migrated databases (`20261125205907_InitialRmsSchema.cs:284-287`).
5. **Pre-existing Employee Lifecycle & Security Gaps (Outside the 6 Fixes but Adjacent):**
   - `DeleteEmployee` (`EmployeesController.cs:248-264`) does not demote the deleted employee's manager when no active reports remain.
   - `AuthController.ChangePassword` (`AuthController.cs:118, 123`) and `EmployeesController.CreateEmployee` (`EmployeesController.cs:140`) still read/write plaintext passwords.

---

## 8. Final Status Matrix

| Bug | Status | Code Evidence | Test Evidence | Remaining Risk |
|---|---|---|---|---|
| HR Self-Approval | **FIXED BUT NOT FULLY VERIFIED** | `RequestStateMachineService.cs:79,100` (`requestOwnerId == approverId` returns `false`); `TransactionService.cs:205-206,250-251` passes `transaction.EmployeeId`; `TransactionsController.cs:157,177` returns `403`. | Unit tests in `ManagerDecisionTests` (6/6) passed; HR approving another employee passed in `LeaveBalanceApiTests`. **No HTTP API tests for HR self-approve/self-reject.** | Medium — API-level self-decision tests missing; no HR administrative grant workflow exists to verify grant authorization. |
| Unpaid & Bonus Leave | **PARTIALLY FIXED** | `database-setup.sql:121`, `010_leave_policy_and_response_message.sql:12`, and live DB set Unpaid `Sign=0`; `LeaveBalanceService.cs:107` uses `CalculateBalanceImpact`; `TransactionRequestValidator.cs:24-25` & `TransactionService.cs:192-193` block Type 4 Bonus Leave. **No HR grant endpoint or Regular/Casual split exists.** | Only unit test `LeavePolicyTests.Unpaid_leave_has_visible_days_but_no_paid_balance_impact` passed + `SchemaCompatibilityTests` passed. **0 of 8 required integration tests executed.** | High — **`DemoDataSeeder.cs:35,37,146` crashes (regression)** on Type 4; HR cannot grant Bonus Leave via API; Dashboard still omits Unpaid Leave. |
| Sick Leave Duration | **FIXED BUT NOT FULLY VERIFIED** | `LeaveCalculationService.cs:20-32` decouples `CalculateLeaveDays` (`Unit × days`) from `CalculateBalanceImpact` (`× Sign`); `TransactionService.cs:355` & `LeaveBalanceService.cs:107` updated; `Dashboard.jsx:136` & `exportCsv.js:15` consume `calculatedDays`. | Unit test `LeavePolicyTests.Sick_leave_has_visible_days_but_no_paid_balance_impact` (3-day) & frontend `exportCsv.test.js` passed. **1-day, HalfDay, `LeaveBalanceService` DB test, and API test not executed.** `QuarterDay` type absent. | Low–Medium — Core math is clean, but lacks API/DB runtime verification; Dashboard bar tooltip still says `"Requests"`. |
| ResponseMessage Truncation | **FIXED BUT NOT FULLY VERIFIED** | `Transaction.cs:29-30` (`[MaxLength(1000)]`), `database-setup.sql:77`, `010_leave_policy_and_response_message.sql:11`, `20261125205907_InitialRmsSchema.cs:132`, `RmsSchemaVerifier.cs:33`, and live LocalDB (`max_length=2000`) all align with DTO/service `1000`-char limit. | `DtoValidationTests` (1,000 valid / 1,001 invalid) and `SchemaCompatibilityTests` passed. **No end-to-end DB persistence test saving 500/501/1,000-char messages or HTTP 400 test for 1,001 chars.** | Low — Schema and limits match across all layers, but runtime SQL write verification and live EF baseline adoption remain pending. |
| Cross-Year Validation | **REGRESSION INTRODUCED** | `TransactionRequestValidator.cs:53-77` splits requests by calendar year and clips pending reservations to `[yearStart, yearEnd]`, **but line 61 passes `yearEnd` (`Dec 31`) instead of `segmentEnd` to `GetLeaveBalanceAsync`.** | **0 of 7 required cross-year test scenarios exist or passed.** Existing unaffordable cross-year test in `TransactionValidationTests` failed due to missing `EmployeeId = 2`. | **Critical** — Probation employees can bypass the 6-month probation guard to submit paid Annual Leave, and tenured employees can spend full Dec 31 entitlement in January; `UpdateTransactionAsync` lacks employee-level concurrency lock. |
| Soft-Deleted Manager Reassignment | **PARTIALLY FIXED** | `EmployeesController.cs:317` returns early when `manager is null || manager.IsDeleted` (fixing reassignment away from a deleted manager), while lines `196-198` still reject inactive `request.ManagerId` — **causing HTTP 400 when updating an employee without changing their soft-deleted manager.** | Only `EmployeeLifecycleTests` (soft-delete + active manager to `null`) passed. **Zero tests exist for soft-deleted manager reassignment, unchanged deleted manager, or inactive new manager rejection.** | Medium — Required Scenario #3 still returns HTTP 400; `DeleteEmployee` does not update the deleted employee's manager status; no automated tests for soft-deleted manager paths. |
