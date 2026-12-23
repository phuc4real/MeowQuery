# MeowQuery

[![CI](https://github.com/phuc4real/MeowQuery/actions/workflows/ci.yml/badge.svg)](https://github.com/phuc4real/MeowQuery/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/phuc4real/MeowQuery)](https://github.com/phuc4real/MeowQuery/releases/latest)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

A local [MCP](https://modelcontextprotocol.io) server that gives coding agents safe access to SQL Server, PostgreSQL and SQLite.

- **Three tools:** explore the schema, run SQL, and read execution plans.
- **Read-only guardrails:** writes are refused, and what runs is rolled back or can't write.
- **Masking of personal data:** strict by default once turned on. It refuses SQL that could reveal a masked value.
- **Audit log:** one JSON line for each call, never with the results.

> [!WARNING]
> Query results go into the agent's context. Before you use a database that holds real personal data, turn on [strict masking](docs/masking.md) with a rule for every such column, **and** use a login that can't read those columns. Masking is a guardrail, not access control.

## Quick start

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Download the `.nupkg` of the [latest release](https://github.com/phuc4real/MeowQuery/releases/latest) into a folder, then install it as a global tool:

```
dotnet tool install -g MeowQuery --source <folder>
```

**Try it** on a made-up sample shop, with no database of your own:

```
claude mcp add meow-demo -- C:\Users\me\.dotnet\tools\meowquery.exe --demo
```

**Use your own database:**

1. Write a config file, for example `C:\Users\me\.meowquery\app.json`:

   ```json
   {
     "Sources": [
       { "Id": "dev", "Dsn": "sqlserver://app_reader:${DB_PASSWORD}@127.0.0.1:1433/app?trustServerCertificate=true" }
     ],
     "Tools": [
       { "Name": "execute_sql", "Source": "dev", "ReadOnly": true },
       { "Name": "search_objects", "Source": "dev" },
       { "Name": "explain_sql", "Source": "dev", "ReadOnly": true }
     ]
   }
   ```

2. Set `DB_PASSWORD` and check the config:

   ```
   meowquery --config C:\Users\me\.meowquery\app.json --validate
   ```

3. Add it to Claude Code, which keeps `--env` values as plain text in its own config:

   ```
   claude mcp add meowquery --env DB_PASSWORD=<password> -- C:\Users\me\.dotnet\tools\meowquery.exe --config C:\Users\me\.meowquery\app.json
   ```

### Use with MeowHub

Add a "Local command (stdio)" with the full path of `meowquery.exe`, the arguments `--config <absolute path>`, only the password as a secret variable, and a tool timeout of 60 s. The [MeowHub guide](docs/meowhub.md) has the reasons and the details.

## Tools

| Tool | What it does |
|---|---|
| `search_objects` | Finds schemas, tables, views, columns, indexes, procedures and functions |
| `execute_sql` | Runs one or more SQL statements |
| `explain_sql` | Returns a statement's execution plan, without running it by default |

## Supported databases

| Database | Versions | Tested on |
|---|---|---|
| SQL Server | 2016 or later, Azure SQL | 2022, LocalDB 2025 |
| PostgreSQL | 13 or later | 13, 17 |
| SQLite | 3.x files | Local files, WAL mode included |

Azure SQL is not tested yet. See [Databases](docs/databases.md) for the limits of each.

## Documentation

| Guide | Contents |
|---|---|
| [Configuration](docs/configuration.md) | Settings, connections, environment variables, updating |
| [Authentication](docs/authentication.md) | Windows, NTLM and Entra ID logins for SQL Server |
| [Tools](docs/tools.md) | How each tool behaves, error codes |
| [Security](docs/security.md) | Read-only mode, passwords, audit log |
| [Masking](docs/masking.md) | Rules, strategies, what strict mode refuses |
| [Databases](docs/databases.md) | Permissions, limits and troubleshooting for each database |
| [MeowHub](docs/meowhub.md) | Setup behind MeowHub's gateway |
| [Development](docs/development.md) | Build, test and package |

## License

[MIT](LICENSE). The package also carries libraries of other projects under their own licenses, listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
