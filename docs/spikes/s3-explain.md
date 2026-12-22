# Spike S3: how `explain_sql` gets plans without writing

> Plan: `plan.md` M2, S3. Date: 2026-12-22. SQL Server 2022 CU28 (16.0.4335.5, Developer Edition), PostgreSQL 17.12 and 13.23, each in a scratch container on Kiri. `Microsoft.Data.SqlClient` 7.0.1, `Npgsql` 10.0.3 with SQL rewriting off (as in M1.4).
> Code: `spikes/S3.ExplainMechanics` (`s3 mssql "<cs>"`, `s3 pg "<cs>"`). Each case runs as `explain_sql` would, then a check on a new connection shows what is still there.

## Decisions it rests on (owner, 2026-12-22)

- An estimated plan may be asked for `INSERT`, `UPDATE`, `DELETE` and `MERGE` too, on any tool, read-only included, since nothing runs. Layer 2 and the escape check still apply.
- `explain_sql` takes **exactly one** `SELECT` / `WITH` / `INSERT` / `UPDATE` / `DELETE` / `MERGE` statement, for estimated and actual plans alike. Anything else is `VALIDATION_ERROR`.

## SQL Server: estimated plan

`BeginTransaction()`, `SET SHOWPLAN_XML ON` (a batch of its own), the SQL, `SET SHOWPLAN_XML OFF`, then `CURRENT_TRANSACTION_ID()`, `@@TRANCOUNT`, `DB_NAME()`, `@@OPTIONS`, then `Rollback()`. Login `sa`.

| SQL | Result | Ran? |
|---|---|---|
| `SELECT`, `INSERT`, `UPDATE`, `DELETE`, `MERGE`, `INSERT … OUTPUT`, `SELECT INTO` | a plan | no: counts, identity and tables unchanged |
| `NEXT VALUE FOR`, `INSERT` firing a trigger, `DELETE` with an `INSTEAD OF` trigger that throws | a plan | no: the sequence, the trigger's table and the guarded row unchanged |
| `EXEC dbo.p_ins` | a plan of the procedure's `INSERT` | no |
| `EXEC('…')`, `sp_executesql` | a short plan (`EXECUTE STRING` / `EXECUTE PROC`) | no |
| `COMMIT; INSERT`, `ROLLBACK; INSERT`, `BEGIN TRAN … COMMIT` | a plan | no: transaction id and `@@TRANCOUNT` unchanged, no row |
| `SET IMPLICIT_TRANSACTIONS ON`, `SET XACT_ABORT ON`, `SET NOCOUNT ON`, `USE master` | a plan | no: options and database unchanged afterwards |
| `CREATE TABLE`, `TRUNCATE`, `UPDATE STATISTICS`, `DBCC FREEPROCCACHE`, `CHECKPOINT`, `WAITFOR DELAY '00:00:02'`, `RAISERROR`, `PRINT` | a plan | no: no table, statistics date unchanged, `WAITFOR` took 1 ms |
| `SELECT` on a column with no statistics | a plan | no new auto-created statistics (2 → 2) |
| `SELECT CURRENT_TRANSACTION_ID()` | **a plan, not the value** | — |
| `SET SHOWPLAN_XML OFF; INSERT …` | error 1067 (SET SHOWPLAN must be alone in its batch) | no, but **the transaction was ended**: id changed, `@@TRANCOUNT` 0 |
| `SET SHOWPLAN_XML OFF` alone | no result set: SHOWPLAN is off for what follows | — |
| `SELEC 1` | error 2812 (read as a procedure call) | — |
| missing table | error 208 | — |
| two statements | **one** plan document covering both | — |

Nothing ran under SHOWPLAN, transaction control and session `SET`s included. Results:

1. **The escape check has to come after `SET SHOWPLAN_XML OFF`.** With it on, the check's own `SELECT` returns a plan.
2. **Some errors end the transaction** (1067 above, 262 below). That is the case M1.3 already handles: an id that changed after an error with `@@TRANCOUNT` 0 returns the database's error, and the connection is discarded.
3. The single-statement rule keeps out `SET SHOWPLAN_XML OFF`. The classifier refuses session `SET` statements anyway.
4. **SHOWPLAN does not leak through the pool.** A connection closed with it on and opened again from the pool (`MaxPoolSize = 1`) answered `SELECT 1` with a row: the pool's reset turns it off. Discarding the connection after an error is still the rule, as in M1.3.

## SQL Server: actual plan (`analyze`)

`BeginTransaction()`, `SET STATISTICS XML ON`, the SQL with every row read and dropped, `SET STATISTICS XML OFF`, the checks, `Rollback()`. Login `sa`.

| SQL | Result sets | After the rollback |
|---|---|---|
| `SELECT` of 10,000 rows | the rows, then one plan with `ActualRows` | — |
| `UPDATE`, `DELETE` | one plan with `ActualRows` | unchanged |
| `INSERT` into an identity table | one plan | **identity used up** (10000 → 10001) |
| `NEXT VALUE FOR` | the row, then the plan | **sequence moved** (1 → 2) |
| `INSERT` firing a trigger | **two plans**: the statement's and the trigger's | the trigger's table unchanged |
| `DELETE` with an `INSTEAD OF` trigger that throws | error 50001 | **transaction ended** (id changed, `@@TRANCOUNT` 0), data unchanged |
| scalar UDF | the rows, then one plan | — |
| `1/0` | error 8134 | transaction still open |

Results:

1. A plan result set is one column named `Microsoft SQL Server 2005 XML Showplan`. The rows of the query come **before** it, so they have to be read (and dropped) to reach the plan. `QueryTimeout` covers that.
2. **A statement can give several plans** (triggers, and procedures and functions in general). `plan` holds all of them, in order.
3. Identity and sequence values are used up, as PRD FR-2.5 warns.

## SQL Server: permissions

| Login | Estimated `SELECT` | Estimated `UPDATE` / `INSERT` | `analyze` `SELECT` |
|---|---|---|---|
| `db_datareader` | **error 262** (SHOWPLAN permission denied), transaction ended | — | error 262 |
| `db_datareader` + `GRANT SHOWPLAN` | a plan | **error 229** (UPDATE/INSERT permission denied) | the rows and an actual plan |

- A read-only login needs **`GRANT SHOWPLAN`**. The error for 262 should say so. The README should say so too, next to the advice to use a login that can only read.
- **An estimated plan of a write needs the right to write.** A login that can only read gets error 229. So DML plans on a read-only tool only work when the login itself may write: read-only is then the tool's guardrail, as FR-4.1 says.

## PostgreSQL: estimated plan

`BEGIN TRANSACTION READ ONLY`, `EXPLAIN (FORMAT JSON) <sql>`, `ROLLBACK`. Same results on 13 and 17 except `MERGE`.

| SQL | Result | Ran? |
|---|---|---|
| `SELECT`, `INSERT`, `UPDATE`, `DELETE` | a JSON plan (`[{"Plan": …}]`) | no |
| `MERGE` | a plan on 17; **syntax error on 13** (`MERGE` is 15+) | no |
| `INSERT` with a `serial`, `nextval()`, a volatile function that inserts, an `INSERT` firing a trigger, a data-modifying CTE | a plan | no: the sequence, the function's table and the trigger's table unchanged |
| `CREATE TABLE AS`, `SELECT INTO` | a plan | no table |
| `CREATE TABLE`, `CALL`, `EXPLAIN …` | error 42601 (EXPLAIN doesn't take them) | — |
| two statements | error 42601 (one command per prepared statement) | — |
| `$1` | **error 08P01, and Npgsql marks the connection `Broken`**; the `ROLLBACK` then fails | — |
| `EXPLAIN (GENERIC_PLAN) … $1` (16+) | the same 08P01: Npgsql's extended protocol binds zero parameters | — |
| a role with `SELECT` only, `UPDATE` | error 42501 (permission denied) | — |

- `EXPLAIN` without `ANALYZE` is allowed inside a `READ ONLY` transaction even for writes: the read-only check is skipped for explain-only (as the source of `ExecutorStart` says).
- As on SQL Server, a plan of a write needs the right to write.
- **`$1`:** M1.4 already found that Npgsql closes the connection after it. `explain_sql` gets the same handling as `execute_sql`. `GENERIC_PLAN` is not for v1.0.

## PostgreSQL: actual plan (`analyze`)

`BEGIN`, `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) <sql>`, `ROLLBACK`. Same results on 13 and 17.

| SQL | Result | After the rollback |
|---|---|---|
| `SELECT` | plan with `Actual Rows`; top-level keys `Plan`, `Planning`, `Planning Time`, `Triggers`, `Execution Time` | — |
| `UPDATE`, `DELETE`, a volatile function that inserts, an `INSERT` firing a trigger | plan | unchanged |
| `INSERT` with a `serial`, `nextval()` | plan | **sequence moved** |
| `1/0` | error 22012 | — |
| `ANALYZE` of an `UPDATE` in a `READ ONLY` transaction | error 25006 | — |
| `SET LOCAL statement_timeout = 1000`, `pg_sleep(3)` | error 57014 | — |

- The rows of the query are not returned by `EXPLAIN ANALYZE`, so nothing has to be dropped.
- `READ ONLY` would refuse `ANALYZE` of a write (25006), which matches FR-2.5: `analyze` is only for tools that are not read-only.

## Plan sizes

Plans of these small queries: SQL Server 2–5 KB of XML, PostgreSQL 0.2–2 KB of JSON. A 12-table join on PostgreSQL: 16 KB, 24 nodes. Both are far below `MaxResponseChars` (80,000), so cutting a plan is the rare case: test it with a forced small `MaxResponseChars`.

## For M2

- **Classifier for `explain_sql`:** exactly one statement, of kind `SELECT` / `WITH` / `INSERT` / `UPDATE` / `DELETE` / `MERGE`, for both modes, on both engines. Not the `execute_sql` read-only rules, which would refuse DML.
- **SQL Server estimated:** `SET XACT_ABORT OFF`, transaction, `SHOWPLAN_XML ON`, the statement, `SHOWPLAN_XML OFF`, escape check, rollback. Error or escape: discard the connection.
- **SQL Server `analyze`:** transaction, `STATISTICS XML ON`, the statement with rows read and dropped, `STATISTICS XML OFF`, escape check, rollback. Every plan result set goes into `plan`.
- **PostgreSQL estimated:** `BEGIN TRANSACTION READ ONLY`, `EXPLAIN (FORMAT JSON) <sql>`, rollback. **`analyze`:** `BEGIN` (read-write), `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) <sql>`, rollback. `statement_timeout` as in M1.4.
- **Errors:** 262 says to grant `SHOWPLAN`. 229 and 42501 on a plan of a write say that the login needs the right to write even for a plan.
- **Docs:** `GRANT SHOWPLAN` for SQL Server logins; identity and sequence values used up by `analyze`.
