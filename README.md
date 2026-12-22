# MeowQuery

A local MCP server (stdio) that lets a coding agent read a database's schema, run queries and see execution plans. C# / .NET 10, for SQL Server and PostgreSQL.

**Status: in development.** On SQL Server (`sql` auth), `execute_sql` and `search_objects` work. `explain_sql`, PostgreSQL, masking and the audit log are not built yet. See `plan.md` for progress and `product.md` for the requirements.

Read-only mode (`--readonly`) is a guardrail, not a permission boundary. Use a login that can only read where it matters.

The integration tests need Docker. Run the tests one project at a time, because one of them measures the start-up time: `dotnet test --solution MeowQuery.slnx -c Release --max-parallel-test-modules 1`.

```
dotnet build -c Release
dotnet test --solution MeowQuery.slnx -c Release
dotnet run --project src/MeowQuery.Cli -- --help
```

License: MIT.
