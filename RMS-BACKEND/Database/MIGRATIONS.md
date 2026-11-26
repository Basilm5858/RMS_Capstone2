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

Use these commands only after the review gate is accepted:

```powershell
# Fresh empty LocalDB RMS: creates the database through the one EF migration chain.
dotnet run --project RMS-BACKEND -- --apply-migrations

# Existing RMS: verifier first, then records only the baseline history row.
dotnet run --project RMS-BACKEND -- --apply-migrations --adopt-existing-baseline
```

`UseSqlOutputClause(false)` is explicitly configured for the three trigger-backed EF entities (`Employees`, `Statuses`, and `Transactions`), so EF does not generate incompatible SQL Server `OUTPUT` statements. The migration baseline preserves the trigger behavior; it does not turn off generated values or bypass triggers.

The `--allow-disposable-database` switch exists solely for isolated validation databases whose names start with `RMS_EF_Test_`; it does not broaden the production/adoption target. Never use it for an original RMS database.

## Rollback policy

- `20261125205907_InitialRmsSchema` represents an existing RMS schema baseline.
- It is **intentionally non-reversible**: `Down()` fails immediately with `NotSupportedException` before generating any destructive SQL operations.
- **`dotnet ef database update 0` is prohibited** against any RMS database.
- **Recovery must use a verified backup and restore procedure:** restore a verified `COPY_ONLY, CHECKSUM` backup to an isolated database first, review the data gap, and obtain explicit approval before replacing any live database.
- **Forward corrective migrations** are the supported schema-change strategy for all subsequent schema updates.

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
