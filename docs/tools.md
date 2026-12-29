# Tools

[← README](../README.md)

Each source gets three tools, or only those listed for it in `Tools`. With several sources their names end in `_<Id>`.

## `search_objects`

Finds schemas, tables, views, columns, indexes, procedures and functions, in more or less detail (`names`, `summary`, `full`). At `full` detail it marks the masked columns.

## `execute_sql`

Runs one or more statements, and stops at the first error. Results are cut at `MaxRows` rows and `MaxResponseChars` characters. When columns are [masked](masking.md), `masked` names them.

SQL is split into statements at each `;`. On SQL Server:

- A `GO` line also ends a batch, as in Microsoft's tools. `GO 5` is not supported.
- Everything from a `DECLARE` to the end of the batch stays one statement, so that the variables live.
- On a read-only tool `@@ROWCOUNT` is always 1 after a `;`, because MeowQuery checks the transaction after each statement.

## `explain_sql`

Takes one `SELECT`, `WITH`, `INSERT`, `UPDATE`, `DELETE` or `MERGE`. By default it returns the estimated plan, and nothing runs. The plan is XML from SQL Server, JSON from PostgreSQL, and text from SQLite.

- **SQL Server needs the SHOWPLAN permission:** `GRANT SHOWPLAN TO <user>` in the database.
- **A plan of a write needs the right to make that write**, on SQL Server and PostgreSQL, even though nothing runs.

**`analyze: true`** runs the statement in a transaction that is always rolled back, and returns the actual plan. On SQLite it is the same plan, with the time and the number of rows. Only a tool that is not read-only has it. Identity and sequence values are used up all the same, and what a trigger or function does outside the transaction stays.

## Errors

A failed call has `"success": false`, a message and one of these codes:

| Code | Meaning |
|---|---|
| `VALIDATION_ERROR` | A wrong argument, or SQL that the tool doesn't take, such as `GO 5` |
| `READONLY_VIOLATION` | Not allowed on a read-only tool |
| `MASKING_VIOLATION` | The SQL uses a masked column in a way that could show its values. The message says which way |
| `TIMEOUT` | The call took longer than `QueryTimeout` |
| `SOURCE_UNAVAILABLE` | Can't connect or log in. The next call tries again |
| `EXECUTION_ERROR` | The database's own error |
| `INTERNAL_ERROR` | Anything else. The log on stderr names it |
