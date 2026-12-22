# Spike S2: what escapes SQL Server read-only layer 2

> Plan: `plan.md` M1.0, S2. Date: 2026-12-21. SQL Server 2022 CU28 (16.0.4335.5, Developer Edition) in a scratch container on Kiri, `Microsoft.Data.SqlClient` 7.0.1, login `sa`.
> Code: `spikes/S2.SqlServerReadOnly`. Each statement runs as layer 2 would: `BeginTransaction()`, the statement, `Rollback()`. Then a check on a new connection shows what is still there.

## Results

| Statement | Inside the transaction | Still there after the rollback? |
|---|---|---|
| `INSERT` | ran | no |
| `INSERT` into an identity table | ran | **the identity value is used up** (`IDENT_CURRENT` = 2) |
| `SELECT NEXT VALUE FOR` a sequence | ran | inconclusive here (`current_value` 1); Microsoft documents that sequence values are not rolled back |
| `UPDATE STATISTICS`, `TRUNCATE`, `DROP TABLE`, `CREATE INDEX`, `SELECT … INTO` | ran | no |
| `INSERT` that fires a trigger writing another table | ran | no |
| `SET IMPLICIT_TRANSACTIONS OFF; INSERT …` | ran | no |
| `EXEC('INSERT …')`, `sp_executesql N'INSERT …'` | ran | no |
| `CREATE LOGIN` | ran | no |
| **`COMMIT; INSERT …`** | ran | **yes: the row was saved** |
| **`COMMIT; INSERT …; BEGIN TRAN`** | ran | **yes: the row was saved** |
| **`ROLLBACK; INSERT …`** | ran | **yes: the row was saved** (autocommit after the user's rollback) |
| `DBCC FREEPROCCACHE`, `DBCC DROPCLEANBUFFERS`, `CHECKPOINT` | ran | **their effects are not transactional** (server-wide caches cleared, a checkpoint written) |
| `CREATE DATABASE`, `ALTER DATABASE` | error 226: not allowed in a multi-statement transaction | — |
| `BACKUP DATABASE` | error 3021 | — |
| `CREATE FULLTEXT CATALOG`, `sp_configure` + `RECONFIGURE` | error 574 | — |
| `KILL` | error 6115 | — |
| `xp_cmdshell`, `OPENROWSET` | error 15281 (off by default) | — |
| `WAITFOR DELAY`, `SELECT` | ran | — |

`ApplicationIntent=ReadOnly` with no availability group: an `INSERT` **ran and was saved**. It does nothing on a standalone server.

After a `COMMIT` or `ROLLBACK` inside the user's SQL, `SqlTransaction.Rollback()` did not throw. So the client can't tell from the rollback that the transaction was already ended.

## Second part (2026-12-22): which check sees an escape

`@@TRANCOUNT` and `CURRENT_TRANSACTION_ID()` read on the same connection before and after the batch, before the rollback. Same image, new scratch container, run with `--escape-check` (`EscapeCheck.cs`). The transaction columns were the same for `sa` and for a login with only `db_datareader` (its `INSERT`s fail with error 229). "Saved" is for `sa`.

| Batch | Error | `@@TRANCOUNT` after | Transaction id | Saved? |
|---|---|---|---|---|
| `SELECT`; `INSERT`; nested `BEGIN TRAN … COMMIT`; `SAVE TRAN` + `ROLLBACK TRAN s` | — | 1 | same | no |
| `COMMIT; INSERT` | — | 0 | changed | **yes** |
| `COMMIT; INSERT; BEGIN TRAN`, `ROLLBACK; INSERT; BEGIN TRAN`, the first one inside `EXEC('…')` | — | **1** | changed | **yes** |
| `COMMIT; SET IMPLICIT_TRANSACTIONS ON; INSERT; COMMIT; SELECT` | — | **1** | changed | **yes** |
| `COMMIT; INSERT; BEGIN TRAN; SELECT 1/0` | 8134 | **1** | changed | **yes** |
| `SELECT 1/0`; a missing table | 8134; 208 | 1 | same | no |
| `SELECT CAST('a' AS int)`; `SET XACT_ABORT ON; SELECT 1/0` | 245; 8134 | **0** | changed | no: an ordinary error that rolled back |

- `@@TRANCOUNT` = 0 is wrong both ways: it misses every escape that opens a new transaction, and it flags ordinary errors.
- The transaction id changed in every escape. It also changes after an error that rolls back, so an error with `@@TRANCOUNT` 0 can't be told from an escape followed by such an error. `CURRENT_TRANSACTION_ID()` exists since SQL Server 2016, the minimum version (A-5).
- The first part was run again in the same container, with the same results.

## Conclusions for MeowQuery

1. **Layer 1 is the only barrier against transaction control.** On a read-only tool the classifier rejects `COMMIT`, `ROLLBACK`, `BEGIN TRAN`, `SAVE TRAN`, `SET IMPLICIT_TRANSACTIONS` and any `EXEC`/`sp_executesql` (which could carry them). The PRD already allows transaction control only on writable tools (FR-2.3), and only allow-listed procedures (FR-4.1). The corpus gets every form found here, plus case, comment and Unicode variants.
2. **Everything not on the allow-list is rejected**, which covers `DBCC`, `CHECKPOINT`, `KILL`, `SHUTDOWN`, `RECONFIGURE` and `WAITFOR`. The allow-list approach (FR-4.1) holds. `SHUTDOWN` was not run here (it would stop the server); the classifier and corpus cover it.
3. **Detection on top of layer 2 [Proposal, changed 2026-12-22]:** MeowQuery compares `CURRENT_TRANSACTION_ID()` before and after the user's batch, on the same connection and before the rollback. If it changed, the call returns `READONLY_VIOLATION`, the connection is discarded, and the audit records it. The exception is an error with `@@TRANCOUNT` 0: the database's own error is returned and the connection discarded. This finds an escape after the fact. It does not prevent one, so layer 1 stays the defense.
4. **Identity and sequence values used inside the rolled-back transaction stay used.** This matches the caveat in FR-4.1 and FR-2.5.
5. **`ApplicationIntent=ReadOnly` gives nothing on a standalone server.** The README says so, and recommends a read-only login (R-1), for example `db_datareader` with no other rights.

## Decisions

- PRD v1.0.4: FR-4.1's SQL Server row gets these findings and the `@@TRANCOUNT` check (point 3).
- PRD v1.0.5: the check compares the transaction id instead (second part).
- M1.2's classifier and M1.3's corpus take points 1 and 2. M1.3 adds the check of point 3.
