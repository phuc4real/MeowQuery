# Configuration

[← README](../README.md)

## Where a setting comes from

In this order:

1. A command-line flag. `meowquery --help` lists them.
2. An environment variable `MEOWQUERY__Section__Key`, such as `MEOWQUERY__Defaults__MaxRows=100` or `MEOWQUERY__Sources__0__Host=…`.
3. The config file.

`${VAR}` and `${VAR:-default}` in a value are filled in from the environment. An unknown setting is an error. Relative paths start at the config file's folder.

## Settings

| Setting | Default | |
|---|---|---|
| `Defaults.MaxRows` | 400 | Rows of a result, 0 for no limit |
| `Defaults.QueryTimeout` | 40 | Seconds, for a whole call |
| `Defaults.ConnectionTimeout` | 15 | Seconds |
| `MaxResponseChars` | 80000 | Characters of an answer |
| `ToolNameSuffix` | `auto` | `auto`: names end in the source's `Id` when there are several. `always`, `never` |
| `Sources[]` | required | See [Sources](#sources) |
| `Tools[]` | all three | `Name`, `Source`, `ReadOnly` (false), `MaxRows` |
| `Masking` | off | `Enabled`, `Mode` (`strict`; or `best-effort`), `Presets`, `Rules`, `Exclude`, `HashSalt`. See [Masking](masking.md) |
| `Audit.Enabled` | true | See [Audit log](security.md#audit-log) |
| `Audit.Directory` | app data | |
| `Audit.RollingInterval` | `Day` | Or `None` |
| `Audit.MaxFileSizeMB` | 100 | A new file at this size |
| `Audit.RetainedFileCount` | 30 | Older files are deleted |
| `Audit.SqlText` | `redact-literals` | The SQL without its values. Or `full`, `hash-only` |

## Sources

A source has an `Id`: at most 24 lower-case letters and digits, with single `_` or `-` between them. It may have a `Description` for the agent, `MaxRows` and `MaxPoolSize` (10). It says where to connect in one of three ways.

### `Dsn`

| Database | Example |
|---|---|
| SQL Server | `sqlserver://user:${PASSWORD}@host:1433/database?encrypt=true&trustServerCertificate=true` |
| PostgreSQL | `postgres://user:${PASSWORD}@host:5432/database?sslmode=verify-full&sslrootcert=ca.pem&search_path=app` |
| SQLite | `sqlite:///C:/data/app.db`, or `sqlite:///./app.db` from the config file's folder |

A password written out must be percent-encoded, one from `${VAR}` not.

### Fields

| Database | Fields |
|---|---|
| SQL Server, PostgreSQL | `Type` (`sqlserver`, `postgres`), `Host`, `Port`, `Database`, `User`, `Password` |
| SQL Server also | `Authentication` (`sql`, or one of [these](authentication.md)), `Domain`, `Encrypt`, `TrustServerCertificate`, `InstanceName`, `ApplicationIntent` |
| PostgreSQL also | `SslMode` (`disable`, `require`, `verify-ca`, `verify-full`), `SslRootCert`, `SearchPath` |
| SQLite | `Type` (`sqlite`) and `Path` only |

With no `SslMode` set (or `sslmode` in a DSN), a **remote** PostgreSQL host requires TLS (`require`), while `localhost` or a Unix socket prefers it (`prefer`). Set `SslMode` to choose otherwise, and give `SslRootCert` to check the server's certificate (`verify-ca`).

### `ConnectionString`

The driver's own connection string, together with `Type`.

## Without a config file

`--dsn` with `--id` replaces the config file for one source. Other programs can see the arguments, so put a DSN that holds a password in `MEOWQUERY_DSN` instead.

## Checking a config

`meowquery --config <path> --validate` connects to each source and exits with:

| Exit code | Meaning |
|---|---|
| 0 | The config is right |
| 1 | A source can't be reached |
| 2 | The config is wrong |

It warns, without changing the exit code, when every tool that runs SQL on a source is read-only but its login may write. Then only MeowQuery's own check stands in the way: use a login that can only read, so that the database refuses a write too.

When it runs as a server, the log goes to stderr and has no SQL or data in it.

## Installing and updating

Install with `-g`. Without it the tool goes into the current repository's manifest, and there is no `meowquery.exe` to point a client at.

To update, stop whatever runs MeowQuery, download the new package and run:

```
dotnet tool update -g MeowQuery --version <version> --source <folder>
```

`meowquery --version` shows what is installed.

**Updating from 1.0 to 1.1:** a config with masking on and no `Mode` becomes strict, so a query such as `WHERE email = …` is refused. `"Mode": "best-effort"` brings the old behaviour back; read [what it lets through](masking.md#best-effort-mode) first.

**Updating to 1.1.1:** a remote PostgreSQL source with no `SslMode` now requires TLS, where before it would accept a plaintext connection. If your server can't do TLS, set `SslMode` to `disable` (or `prefer`) explicitly. This release also hardens strict masking against the bypasses found in the v1.1.0 security audit; no config change is needed for it.

**Updating to 1.2.0:**

- The audit log no longer has the values in the SQL. `"SqlText": "full"` brings them back.
- With masking on, the description of `execute_sql` says so, and MeowHub holds that change until you approve it.
- `--validate` may show a new warning, about a login that may write. The exit code is as before.

**Updating to 1.2.1:** each call in the audit log has a new field, `callId`, after `endClient`. The other fields are as before, and no config change is needed.
