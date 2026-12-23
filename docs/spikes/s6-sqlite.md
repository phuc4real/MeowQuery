# Spike S6: SQLite under MeowQuery

> Plan: `plan.md` M5. Date: 2026-12-23. `Microsoft.Data.Sqlite` 10.0.16 with its bundled SQLite 3.54.0, on Windows.
> Code: `spikes/S6.Sqlite`. Question: what do the lexer, layer 2, timeouts and masking have to know about SQLite and its driver?

## How it cuts SQL

- Comments don't nest: `/* /* */` is a whole one. A CR doesn't end a `--` comment, only a LF does.
- `[a]]` is the name `a` and a stray `]`: there is no doubling inside brackets. `` `a` `` is a name too.
- `$a(')` is one parameter name, quote included. Read in any other way, it can hide a statement.
- **A NUL character makes the driver loop for ever.** No timeout ends that, since no statement is running.

## Layer 2

| Tried on a connection with `Mode=ReadOnly` and `query_only = ON` | Result |
|---|---|
| `INSERT`, `CREATE TEMP TABLE` | Error 8, also after `PRAGMA query_only = OFF` (the `INSERT`) |
| `ATTACH` of a file that isn't there | Error 14, no file made |
| `VACUUM INTO 'file'` | Error 8, **but a file is made**. With `query_only` turned off again, nothing else would stop it |
| `ATTACH` and `VACUUM INTO` with `SQLITE_LIMIT_ATTACHED` at 0 | Error 1, no file made |
| `load_extension()` | "not authorized" |
| `EXPLAIN QUERY PLAN` of an `INSERT` | Works, runs nothing |

- `SELECT * FROM pragma_<name>(value)` sets nothing, for 20 pragmas tried.
- **`PRAGMA hard_heap_limit = 1` is for the whole process** and can't be raised again. Every later call to any SQLite source fails with "out of memory". Found when the corpus was run without the classifier.

## Time limits, locks and the rest

- The driver has no cancellation. A progress handler that looks at the token stops a statement (error 9) within some milliseconds. `sqlite3_interrupt` would miss one that is about to start.
- While another program holds a lock, the driver sleeps and tries again until `CommandTimeout`, and can't be woken.
- `RecordsAffected` after DDL repeats the count of the last write.
- `sqlite3_column_table_name` and `_origin_name` see through aliases, CTEs, subqueries **and views** (they name the table, not the view). A `UNION` gets the origin of its first `SELECT`. An expression has none.

## Decisions

- Lexer rules of its own for SQLite. SQL with a NUL, or with a parameter name that has brackets, is refused.
- Read-only: `Mode=ReadOnly`, `query_only = ON` and no attached databases.
- `hard_heap_limit`, `soft_heap_limit`, `temp_store_directory` and `data_store_directory` are refused on every tool.
- `CommandTimeout` is 1 s, and MeowQuery tries again itself until the call's time is over. Inside a transaction it doesn't: two programs could be waiting for each other.
- One connection for each call, not pooled. A `:memory:` database has one that stays.
- When the SQL names a view, masking rules match by the column's name as well.
