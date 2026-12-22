# MeowQuery

A local MCP server (stdio) that lets a coding agent read a database's schema, run queries and see execution plans. C# / .NET 10, for SQL Server and PostgreSQL.

**Status: in development, not usable yet.** Config, CLI and the MCP host work; the tools answer `INTERNAL_ERROR` until the SQL Server connector is built. See `plan.md` for progress and `product.md` for the requirements.

```
dotnet build -c Release
dotnet test --solution MeowQuery.slnx -c Release
dotnet run --project src/MeowQuery.Cli -- --help
```

License: MIT.
