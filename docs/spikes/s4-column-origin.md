# Spike S4: where a result column comes from

> Plan: `plan.md` M3.1. Date: 2026-12-23. SQL Server 2022 CU28 (the `kiri` test database, only read) and PostgreSQL 17.12 (a scratch container). `Microsoft.Data.SqlClient` 7.0.1, `Npgsql` 10.0.3 with SQL rewriting off.
> Code: `spikes/S4.ColumnOrigin`. Question: PRD FR-10.4 resolves columns through `DbDataReader.GetColumnSchema()`. What does it give?

## SQL Server

| Way | Result |
|---|---|
| `GetColumnSchema()` as the reader comes | **No base table or column at all** |
| The same with `CommandBehavior.KeyInfo` | Has them, but adds hidden key columns to the result and changes how the user's batch is sent. Not used |
| `sys.dm_exec_describe_first_result_set(@sql, NULL, 1)` | Sees through aliases, `*`, joins, CTEs, subqueries, `GROUP BY` and `DISTINCT`. For a view: the table behind it |
| The same with mode 2 | The view itself |

- No origin for: a `UNION`, an expression, `MAX(…)`, a scalar subquery. `EXEC sp_help` gives error 11512. A temporary table comes back as `#t____…`.
- It describes the first result set only.
- It takes 1–3 ms once warm (52 ms the first time), in a round trip of its own.

## PostgreSQL

- `GetColumnSchemaAsync()` leaves the `Base*` names empty, but `NpgsqlDbColumn` has `TableOID` and `ColumnAttributeNumber`. The server sends them with every result, so they cost no round trip. The names come from `pg_attribute`.
- They see through aliases, CTEs, subqueries, and `UPDATE … RETURNING`. A `UNION` or an expression gives 0/0.
- For a view they name **the view**, not the table behind it.

## Decisions

1. SQL Server: ask for modes 1 and 2 in one round trip before the statement, only when masking is on. A rule may name the view or the table.
2. PostgreSQL: use the ids, and look the names up on a second connection. They are kept for at most a minute, and dropped after any statement that may write. If the lookup fails, the column is masked whole.
3. Where the table says little (a temporary table, a view on PostgreSQL) or isn't known, rules and the preset match by the column's name.
