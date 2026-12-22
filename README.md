# MeowQuery

A local MCP server (stdio) that lets a coding agent read a database's schema, run queries and see execution plans. C# / .NET 10, for SQL Server and PostgreSQL.

**Status: in development.** `execute_sql`, `search_objects` and `explain_sql` work on SQL Server (`sql` auth) and PostgreSQL 13 or later. Masking and the audit log are not built yet. See `plan.md` for progress and `product.md` for the requirements.

Read-only mode (`--readonly`) is a guardrail, not a permission boundary. Use a login that can only read where it matters.

## Execution plans

`explain_sql` takes one `SELECT`, `WITH`, `INSERT`, `UPDATE`, `DELETE` or `MERGE` statement. By default it returns the estimated plan, and nothing runs: SQL Server's `SET SHOWPLAN_XML ON` (XML) or PostgreSQL's `EXPLAIN (FORMAT JSON)` (JSON), inside a read-only transaction.

- **SQL Server needs the SHOWPLAN permission:** `GRANT SHOWPLAN TO <user>` in the database.
- **A plan of a write needs the right to make that write**, on both engines, even though nothing runs. A login that can only read gets plans of `SELECT` only.
- **`analyze: true`** runs the statement in a transaction that is always rolled back, and returns the actual plan. It is offered only on a tool that is not read-only. Rows are never returned. Not everything is undone: identity and sequence values are used up, and anything a trigger or function does outside the transaction stays.

The integration tests need Docker. The tests run one project at a time, because one of them measures the start-up time.

```
dotnet build -c Release
dotnet test --solution MeowQuery.slnx -c Release --max-parallel-test-modules 1
dotnet run --project src/MeowQuery.Cli -- --help
```

## Install

```
dotnet pack src/MeowQuery.Cli -c Release -o out
dotnet tool install -g MeowQuery --source out
```

To replace an installed one, stop whatever runs it and run `dotnet tool uninstall -g MeowQuery` first: the version stays the same, so `dotnet tool update` would keep the old one.

A config file, for example `meowquery.json`. The password comes from an environment variable:

```json
{
  "Masking": { "Enabled": false },
  "Sources": [{ "Id": "dev", "Dsn": "sqlserver://${DB_USER}:${DB_PASSWORD}@localhost:1433/app?trustServerCertificate=true" }],
  "Tools": [
    { "Name": "execute_sql", "Source": "dev", "ReadOnly": true },
    { "Name": "search_objects", "Source": "dev" }
  ]
}
```

Check it with `meowquery --config meowquery.json --validate`. In MeowHub, add a "Local command (stdio)" with the full path of the installed file (`%USERPROFILE%\.dotnet\tools\meowquery.exe`), the arguments `--config <full path>`, and the password as a secret environment variable.

If SQL Server listens on `127.0.0.1` only (a container published as `127.0.0.1:1433:1433`, an SSH tunnel), write `127.0.0.1` instead of `localhost`: on Windows its driver gets stuck on the IPv6 address and times out.

License: MIT.
