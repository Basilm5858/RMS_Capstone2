# EF baseline validation report — 2026-11-25

## Scope and safety

The original `RMS` LocalDB database was not adopted, migrated, or otherwise written during this validation. Its `__EFMigrationsHistory` table remains absent. All write tests used disposable databases named `RMS_EF_Test_*`.

## Backup restore verification

- Backup: `outputs/RMS_pre_ef_baseline_20261125_225528.bak`
- `RESTORE VERIFYONLY WITH CHECKSUM`: passed (`The backup set on file 1 is valid`).
- Restored successfully into `RMS_EF_Test_Adoption_20261125` using explicit `MOVE` targets under `outputs/`.
- Restore result: 8 employees; database opened normally.

## Adoption test

Before adoption, the restored copy had 9 business tables, 57 business columns, 16 indexes, 12 foreign keys, 13 check constraints, 3 defaults, 5 enabled triggers, 2 sequences, no computed columns, and no EF history table.

The explicit command was run only against the disposable copy:

```powershell
dotnet run --project RMS-BACKEND -- --apply-migrations --adopt-existing-baseline --allow-disposable-database
```

EF command logging proves it executed only:

1. `CREATE TABLE [__EFMigrationsHistory] ...`
2. one `INSERT` for `20261125205907_InitialRmsSchema` / EF `10.0.2`.

It did **not** log `Applying migration` or issue any `CreateTable`, `CreateSequence`, trigger, lookup, or business-data operation from the initial migration. This proves the initial migration `Up()` was not run during adoption.

The post-adoption inventory was exactly: 10 tables, 59 columns, 17 indexes, 12 FKs, 13 checks, 3 defaults, 5 triggers, 2 sequences, 0 computed columns, and one history row. The one-table/two-column/one-index difference is exactly `__EFMigrationsHistory` and its primary key.

The second normal invocation completed with EF’s `No migrations were applied. The database is already up to date.` No additional history or schema changes occurred.

## Schema and data comparison

Business-table, business-column, and index comparison between original `RMS` and the adopted restored copy reported zero differences in both directions (excluding `__EFMigrationsHistory`). Foreign keys, check constraints, and default constraints also reported zero differences in both directions.

All five trigger names, enabled states, and SHA-256 definition hashes matched. Both sequences matched exactly:

| Sequence | Start | Increment | Current |
| --- | ---: | ---: | ---: |
| `RMS_EmployeeIdSequence` | 1 | 1 | 10 |
| `RMS_TransactionIdSequence` | 1 | 1 | 20 |

All business-row counts and `CHECKSUM_AGG(BINARY_CHECKSUM(*))` values were unchanged by adoption:

| Table | Rows | Checksum |
| --- | ---: | ---: |
| `Employees` | 8 | 357268355 |
| `EmployeeLevels` | 2 | 807 |
| `Statuses` | 11 | -1740498535 |
| `TransactionTypes` | 5 | -286779595 |
| `Transactions` | 16 | -1585283422 |
| `AuthSessions` | 61 | -134151393 |
| `RequestDecisionAudit` | 18 | 1432952577 |
| `MedicalDocuments` | 0 | null |
| `LoginAttempts` | 0 | null |

## Fresh database migration test

Fresh initialization was run against `RMS_EF_Test_FreshFinal_20261125`. EF logged `Applying migration '20261125205907_InitialRmsSchema'` and created all required objects and lookup rows.

Validation passed: 9 business tables, 12 FKs, 13 check constraints, 3 defaults, 5 enabled triggers, 2 sequences, 0 computed columns, one baseline history row, and no `DBCC CHECKCONSTRAINTS` violations. Key compatibility checks passed: `TransactionTypes.Unit` is `decimal(5,2)`; `Transactions.ResponseMessage` is nullable `nvarchar(1000)`; `LeaveRationale` is nullable `nvarchar(500)`; and the expected unique/session and transaction indexes exist.

## Remaining limitation

The fresh EF schema creates eight convention foreign-key indexes that are not present in the legacy RMS schema (plus the expected EF history primary key): employee department/level/manager, medical-document uploader, audit actor, a redundant audit transaction index, and transaction substitute/type indexes. They are additive and do not affect baseline adoption, data, constraints, triggers, or existing RMS behavior. They should be reconciled in a reviewed follow-up if exact physical-index parity between fresh and legacy schemas is required.

NuGet vulnerability metadata could not be reached during builds. Compilation and all executed database validations succeeded; existing package-audit warnings remain for `System.Security.Cryptography.Pkcs` 9.0.4.
