# RMS — Team Developer Handoff Guide

For complete root-cause analyses, exact file/method/line mappings, commit history, and detailed test matrices, see **[RMS_BUG_FIXES_AND_REMEDIATION.md](RMS_BUG_FIXES_AND_REMEDIATION.md)**.

---

## 1. Branch to Review

- **Use branch:** `team/rms-ready-for-review`
- **Code baseline commit:** `99f62dd2c1de436fdff4c8d8dbfbc5264c030b0b` (includes all schema-convergence work from `b148051` and all security remediation commits `bc01300`, `03c2e0f`, `bb768bf`, `effe3b9`, `99f62dd`).
- Do **not** develop directly on `codex/rms-schema-convergence` or historical `security/*` branches.

---

## 2. What Has Been Fixed

1. **Six Business Logic Bugs (`b911532`):**
   - Blocked HR/Board/Manager self-approval and self-rejection (`RequestStateMachineService`).
   - Fixed Unpaid Leave (`Sign = 0`, zero-balance/probation allowed) and blocked self-requested/approved Bonus Leave (`Id = 4`).
   - Fixed Sick Leave `calculatedDays` returning `0` by separating display days (`CalculateLeaveDays`) from signed balance impact (`CalculateBalanceImpact`).
   - Aligned `Transactions.ResponseMessage` to `nvarchar(1000)` matching DTO validation and audit storage.
   - Implemented per-year cross-year balance validation, per-year pending reservation clipping, and employee+request app-locking on `Create`/`Update`.
   - Fixed soft-deleted manager retention during unrelated edits, manager role recalculation on employee soft delete, and active-only bidirectional `RecalculateAllManagers`.
2. **Password & Session Security (`bc01300` → `99f62dd`):**
   - Hashed all password write paths (`InitialAdminProvisioner`, `EmployeesController.CreateEmployee`, `AuthController.ChangePassword`, `DemoDataSeeder`) with ASP.NET Core Identity V3 PBKDF2-HMAC-SHA512 (`100_000` iterations).
   - Added safe opportunistic rehash-on-success on login for legacy plaintext, Identity V2, lower-iteration Identity V3, and legacy-PRF (HMAC-SHA256) Identity V3 hashes, with fail-closed rejection of malformed `AQAAAA*`/V2 and structurally encoded unsupported hashes.
   - Eliminated the `Login` vs. `ChangePassword` session-issuance race using a shared per-employee `WITH (UPDLOCK, HOLDLOCK)` transaction (`dbo.Employees` → `dbo.AuthSessions`) over the shared scoped `ApplicationDbContext`.
3. **EF Core & Operational Reliability (`701cf34` → `b148051`):**
   - Added non-reversible EF baseline + convergence migrations, explicit adoption runner (`RmsMigrationRunner`), read-only verifier (`RmsSchemaVerifier` + `--verify-converged-schema`), no startup auto-migration, and hardened offline adoption runbook (`RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md`).

---

## 3. Prerequisites & Build Commands

- **Backend SDK:** `.NET 10.0` (`RMS-BACKEND.slnx`, `net10.0`; validated on SDK `10.0.403`).
- **Frontend:** Node.js + npm (`FrontEnd/package.json`; validated on Node `v24.22.1`, npm `11.19.1`).
- **LocalDB:** SQL Server Express LocalDB (`(localdb)\MSSQLLocalDB`) required **only** for disposable integration tests.

```powershell
# Backend Release build
dotnet build RMS-BACKEND.slnx -c Release

# Frontend production build
cd FrontEnd
npm install
npm run build
```

---

## 4. Running Tests Safely

### DB-Free Unit Tests (No SQL Server Required)

```powershell
# Backend DB-free unit tests (123 cases; verified 0 DBs created)
dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~DemoDataSeederTests|FullyQualifiedName~DtoValidationTests|FullyQualifiedName~InitialAdminProvisionerTests|FullyQualifiedName~LeavePolicyTests|FullyQualifiedName~LegacyPasswordMigrationUnitTests|FullyQualifiedName~ManagerDecisionTests|FullyQualifiedName~PasswordLifecycleTests"

# Frontend DB-free unit tests (13 cases)
cd FrontEnd
npm test
```

### Disposable-Database Integration Tests (LocalDB Required)

`IsolatedRmsDatabaseFixture` provisions fresh empty migrated databases named `RMS_EF_Test_*`, rejects `RMS`, overrides `ConnectionStrings:DefaultConnection` in-memory, and drops only the database it created on teardown.

```powershell
# All approved disposable-DB integration tests (174 cases; excludes the historical .bak restore test)
dotnet test RMS-BACKEND.Tests/RMS-BACKEND.Tests.csproj -c Release --no-build --filter "FullyQualifiedName!=RMS_BACKEND.Tests.RmsSchemaConvergenceTests.Fresh_and_restored_legacy_databases_converge_to_identical_schema_and_preserve_all_data&FullyQualifiedName!~DemoDataSeederTests&FullyQualifiedName!~DtoValidationTests&FullyQualifiedName!~InitialAdminProvisionerTests&FullyQualifiedName!~LeavePolicyTests&FullyQualifiedName!~LegacyPasswordMigrationUnitTests&FullyQualifiedName!~ManagerDecisionTests&FullyQualifiedName!~PasswordLifecycleTests"
```

- **Note:** `RmsSchemaConvergenceTests.Fresh_and_restored_legacy_databases_converge_to_identical_schema_and_preserve_all_data` restores a historical `.bak` file and is intentionally excluded from routine runs unless specifically reviewing backup-convergence behavior in an isolated environment.

---

## 5. Local Configuration Requirements

- Configure local database connections via .NET User Secrets or environment variables (`ConnectionStrings__DefaultConnection`), never by committing credentials into `appsettings.json` or `appsettings.Development.json`.
- Backend launch profiles live in `RMS-BACKEND/Properties/launchSettings.json` (`http`: `http://localhost:5190`, `https`: `https://localhost:7167;http://localhost:5190`, `ASPNETCORE_ENVIRONMENT=Development`).
- Configure CORS allowed origins (`Cors:AllowedOrigins`) and frontend API base URL (`FrontEnd/.env` / `.env.development`) per environment.
- Never include real passwords, hashes, bearer tokens, or production connection strings in source control, logs, or PR descriptions.

---

## 6. Known Open Issues

- Legacy plaintext verification fallback is **still enabled**; dormant active accounts and soft-deleted accounts (`IsDeleted = 1`) are not migrated by login-time rehash.
- Historical backups predating migration may retain legacy plaintext credentials.
- No HR/admin password-reset HTTP endpoint exists yet (any future endpoint must acquire `EmployeeRepository.LockEmployeeCredentialRowAsync`, update conditionally, and revoke `AuthSessions` in one transaction).
- Minor low-severity polish items (post-commit `LoginAttemptGuard.ClearAsync` error handling, `ChangePassword` exception wrapper / `CancellationToken` forwarding, and outer-transaction guard on `AuthenticateAndIssueSessionAsync`) are detailed in [Section 7 of RMS_BUG_FIXES_AND_REMEDIATION.md](RMS_BUG_FIXES_AND_REMEDIATION.md#7-remaining-open-issues-and-limitations).

---

## 7. Explicitly NOT Authorized

- **Do NOT** run migrations, adoption, seeding, or provisioning against the original `(localdb)\MSSQLLocalDB` database `RMS` or any production database.
- **Do NOT** execute `RMS-BACKEND/Database/LIVE_ADOPTION_RUNBOOK.md` without separate operational approval.
- **Do NOT** remove legacy plaintext verification fallback without completing a separately approved read-only aggregate production audit and retirement cutover.
- **Do NOT** modify historical `.bak` files or force-push/rewrite branch history.
