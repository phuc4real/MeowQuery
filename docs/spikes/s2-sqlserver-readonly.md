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

## Conclusions for MeowQuery

1. **Layer 1 is the only barrier against transaction control.** On a read-only tool the classifier rejects `COMMIT`, `ROLLBACK`, `BEGIN TRAN`, `SAVE TRAN`, `SET IMPLICIT_TRANSACTIONS` and any `EXEC`/`sp_executesql` (which could carry them). The PRD already allows transaction control only on writable tools (FR-2.3), and only allow-listed procedures (FR-4.1). The corpus gets every form found here, plus case, comment and Unicode variants.
2. **Everything not on the allow-list is rejected**, which covers `DBCC`, `CHECKPOINT`, `KILL`, `SHUTDOWN`, `RECONFIGURE` and `WAITFOR`. The allow-list approach (FR-4.1) holds. `SHUTDOWN` was not run here (it would stop the server); the classifier and corpus cover it.
3. **Detection on top of layer 2 [Proposal]:** after the user's batch, on the same connection and before the rollback, MeowQuery reads `@@TRANCOUNT`. If it is 0, the user's SQL ended MeowQuery's transaction: the call returns `READONLY_VIOLATION`, the connection is discarded, and the audit records it. This finds an escape after the fact. It does not prevent one, so layer 1 stays the defense.
4. **Identity and sequence values used inside the rolled-back transaction stay used.** This matches the caveat in FR-4.1 and FR-2.5.
5. **`ApplicationIntent=ReadOnly` gives nothing on a standalone server.** The README says so, and recommends a read-only login (R-1), for example `db_datareader` with no other rights.

## Decisions

- PRD v1.0.4: FR-4.1's SQL Server row gets these findings and the `@@TRANCOUNT` check (point 3).
- M1.2's classifier and M1.3's corpus take points 1 and 2. M1.3 adds the `@@TRANCOUNT` check.
