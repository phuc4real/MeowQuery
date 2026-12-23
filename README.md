# MeowQuery

A local MCP server (stdio) that lets a coding agent read a database's schema, run queries and see execution plans, with read-only guardrails, best-effort masking of personal data, and an audit log. C# / .NET 10, for SQL Server, PostgreSQL 13 or later, and SQLite.

`product.md` has the requirements, `plan.md` the progress.

> **Do not point MeowQuery at a database that holds real personal data.** Masking can be bypassed in v1.0 (see [Masking](#masking)), and results go into the agent's context. When in doubt, assume that a database holds some.

## Quick start

Needs the .NET 10 SDK. Download the `.nupkg` of the [latest release](https://github.com/phuc4real/MeowQuery/releases/latest) into a folder, then:

```
dotnet tool install -g MeowQuery --source <folder>
```

Don't leave out `-g`: without it the tool goes into the current repository's manifest, and there is no `meowquery.exe` to point a client at.

`meowquery --demo` serves a small sample shop, made up and in memory, read-only and with masking on: `claude mcp add meow-demo -- C:\Users\me\.dotnet\tools\meowquery.exe --demo`.

To update, stop whatever runs it, download the new package and run `dotnet tool update -g MeowQuery --version <version> --source <folder>`. `meowquery --version` shows what is installed.

Write a config file, for example `C:\Users\me\.meowquery\app.json`. The password comes from an environment variable:

```json
{
  "Sources": [
    { "Id": "dev", "Dsn": "sqlserver://app_reader:${DB_PASSWORD}@localhost:1433/app?trustServerCertificate=true" }
  ],
  "Tools": [
    { "Name": "execute_sql", "Source": "dev", "ReadOnly": true },
    { "Name": "search_objects", "Source": "dev" },
    { "Name": "explain_sql", "Source": "dev", "ReadOnly": true }
  ]
}
```

Check it, with `DB_PASSWORD` set: `meowquery --config <path> --validate`. The exit code is 0 when it is right, 1 when a source can't be reached, 2 when the config is wrong.

If SQL Server listens on `127.0.0.1` only (a container published as `127.0.0.1:1433:1433`, an SSH tunnel), write `127.0.0.1` instead of `localhost`: on Windows its driver gets stuck on the IPv6 address and times out.

## Use with Claude Code

```
claude mcp add meowquery --env DB_PASSWORD=<password> -- C:\Users\me\.dotnet\tools\meowquery.exe --config C:\Users\me\.meowquery\app.json
```

Claude Code keeps `--env` values as plain text in its own config.

## Use with MeowHub

Add a "Local command (stdio)":

- **Command:** the full path of the installed file, `%USERPROFILE%\.dotnet\tools\meowquery.exe` written out. Not `dnx`: it is a `.cmd`, and MeowHub refuses some characters in the arguments of those.
- **Arguments:** `--config` and the **absolute** path of the config file. MeowHub starts it in your user folder. Never put a DSN there.
- **Secret environment variables:** only the password, and a long random one. MeowHub replaces every secret value in every result, so a short or common one (a user name, a port, a database name) damages the data and can break the JSON. User names, hosts and database names go in the config file. After an import from Claude Code, check which variables are ticked as secret.
- **Tool timeout:** 60 s for `execute_sql` and `explain_sql`. MeowHub's default is 30 s, and MeowQuery may take 55 s (15 s to connect, 40 s for the query).
- **Several databases:** one MeowQuery server for each, while they are few (MeowHub runs at most 8 local servers at once). Otherwise one server with several sources and `"ToolNameSuffix": "always"`.

New tools start turned off in MeowHub. Changes to the config that change a tool's definition are held until you approve them:

| Change | In MeowHub |
|---|---|
| `ReadOnly` turned off | held: the description and annotations change, and `explain_sql` gains `analyze` |
| `ReadOnly` turned on | breaking for `explain_sql`, which loses `analyze`; held for `execute_sql` |
| A source's `Id` or `Description` | held |
| `ToolNameSuffix`, a second source with `auto`, or an `Id` while names have a suffix | the tools get new names: the old ones are gone, the new ones start turned off |
| Row limits, timeouts, passwords, masking, audit | none |

## Tools

Each source gets three tools, or only those listed for it in `Tools`. With several sources their names end in `_<Id>`.

- **`execute_sql`** runs one or more statements, and stops at the first error. Results are cut at `MaxRows` rows and `MaxResponseChars` characters.
- **`search_objects`** finds schemas, tables, views, columns, indexes, procedures and functions, in more or less detail.
- **`explain_sql`** takes one `SELECT`, `WITH`, `INSERT`, `UPDATE`, `DELETE` or `MERGE`. By default it returns the estimated plan, and nothing runs: XML from SQL Server, JSON from PostgreSQL, text from SQLite.
  - **SQL Server needs the SHOWPLAN permission:** `GRANT SHOWPLAN TO <user>` in the database.
  - **A plan of a write needs the right to make that write**, on both engines, even though nothing runs.
  - **`analyze: true`** runs the statement in a transaction that is always rolled back, and returns the actual plan (on SQLite the same plan, with the time and the number of rows). Only on a tool that is not read-only. Identity and sequence values are used up all the same, and what a trigger or function does outside the transaction stays.

SQL is split into statements at each `;`. On SQL Server everything from a `DECLARE` on stays one statement, so that the variables live. On a read-only tool `@@ROWCOUNT` is always 1 after a `;`, because MeowQuery checks the transaction after each statement.

A failed call has `"success": false`, a message and one of these codes:

| Code | Meaning |
|---|---|
| `VALIDATION_ERROR` | A wrong argument, or SQL that the tool doesn't take, such as a `GO` line |
| `READONLY_VIOLATION` | Not allowed on a read-only tool |
| `TIMEOUT` | The call took longer than `QueryTimeout` |
| `SOURCE_UNAVAILABLE` | Can't connect or log in. The next call tries again |
| `EXECUTION_ERROR` | The database's own error |
| `INTERNAL_ERROR` | Anything else. The log on stderr names it |

## Security

- **Read-only is a guardrail, not a permission boundary.** `ReadOnly` or `--readonly` refuses SQL that isn't known to be a read, and runs the rest in a transaction that is rolled back (SQL Server) or `READ ONLY` (PostgreSQL), or on a connection that can't write (SQLite). Use a login that can only read wherever it matters.
- **Without `ReadOnly`, the agent can change data.** There is no confirmation in MeowQuery.
- **Passwords** come from `${VAR}`. They are replaced by `***` in MeowQuery's messages, log and audit log.
- **SQLite has no logins:** whoever can read the file sees all of it, and a tool without `ReadOnly` can `ATTACH` other files. A tool that may write creates a missing file at its first `execute_sql`.

### SQLite files

- **"A write was cut off and left a journal":** a program was killed, or MeowQuery stopped, during a large write. Nothing committed is lost, but a read-only tool can't undo the rest. Run any statement with an `execute_sql` that is not read-only, or open the file once in a program that may write.
- **WAL mode over a network path is not supported.** SQLite needs shared memory for it, so a reader can miss rows without an error. Use a local file, or another journal mode.
- **WAL mode on a read-only tool** can leave an empty `-wal` and a `-shm` file next to the database. In a folder where they can't be made, the database can't be read.
- **`analyze` of a large write** counts against `QueryTimeout`, and undoing it takes some seconds more.

### Windows authentication (SQL Server)

- **`integrated`** connects as the Windows user that runs MeowQuery: `sqlserver://host/database?authentication=integrated`. Prefer it on a machine in the domain: it can use Kerberos. On Linux it needs a Kerberos ticket (`kinit`), and the server's full name as the host. The audit log names the system's user there, not the ticket's.
- **`ntlm`** connects with a domain account from a Windows machine outside the domain, as `runas /netonly` does. Windows only:

  ```json
  { "Id": "dev", "Type": "sqlserver", "Host": "sql01.corp.example", "Database": "app", "Authentication": "ntlm", "Domain": "CORP", "User": "jdoe", "Password": "${AD_PASSWORD}" }
  ```

  - NTLM is an old protocol that Microsoft is phasing out, and some domains block it. Leave `Encrypt` on.
  - **A wrong password counts towards the domain's lockout.** After a refused login MeowQuery doesn't try that source again for 5 minutes; a restart does.
  - `AD_PASSWORD` is the password of a person's account. Keep it in MeowHub's vault rather than in a client's config, which is plain text.

### Masking

Off by default. This turns it on for the columns that the `pii` preset knows, and for those you name:

```json
"Masking": {
  "Enabled": true,
  "Presets": ["pii"],
  "HashSalt": "${MASKING_SALT}",
  "Rules": [
    { "Match": "dev.dbo.Customers.Notes", "Strategy": "full" },
    { "Match": "*.*.*.account_no", "Strategy": "hash" }
  ],
  "Exclude": [{ "Match": "dev.dbo.Products.full_name" }]
}
```

`Match` is `source.schema.table.column`, where `*` stands for any text and case doesn't matter. The most specific rule wins, a rule wins over the preset, and `Exclude` only takes away what the preset found.

| Strategy | Result |
|---|---|
| `full` | `***` |
| `partial` with `KeepFirst`, `KeepLast` | `******5678`, or `***` when nothing would be hidden |
| `email` | `j***@acme.com` |
| `hash` | `h:` and an HMAC-SHA256 with `HashSalt`: the same value always gives the same hash, so it can be joined and grouped |
| `null` | `null` |
| `redact-type` | `<masked:date>` |

The preset goes by exact column names (`email`, `*_email`, `phone`, `*_phone`, `mobile`, `ssn`, `national_id`, `passport_number`, `tax_id`, `first_name`, `full_name`, `customer_name`, `date_of_birth`, `street_address`, `postal_code`, `ip_address`, `card_number` and a few more), ignoring `_`, `-`, spaces and case. It is short on purpose: `address` or `name` is not in it. Write rules for the rest. `search_objects` marks the masked columns at `full` detail.

Masked columns are followed through aliases, joins, CTEs and subqueries. **Not masked in v1.0:**

- Expressions: `UPPER(email)`, `email + ''`, `CAST(…)`, `MAX(email)`, unless their name in the result matches. The same goes for `UNION`.
- What a condition gives away: `WHERE email LIKE 'a%'`.
- On PostgreSQL, a column that a view renames. Write a rule for the view.
- On SQLite, the second and later parts of a `UNION`: the first `SELECT` decides.
- On SQL Server, renamed columns in the second and later result sets of one statement (a procedure's, or everything after a `DECLARE`), or where the server can't describe the statement.
- Text in the database's errors and messages.

For protection that holds, use the database's own: column permissions, views, SQL Server Dynamic Data Masking.

### Audit log

On by default. One JSON line for each tool call, refused and failed ones included, and for each start, stop and wrong config: when, which client, tool and source, the SQL and its hash, the outcome, how many rows, which columns were masked, how long it took. Never the results, nor search arguments. The files are in `%LOCALAPPDATA%\MeowQuery\audit` (`~/.local/share/meowquery/audit` on Linux), named by UTC day. Two MeowQuery processes write to a file each.

**The SQL is stored as it was sent**, with any personal data in its literals. `"SqlText": "hash-only"` stores only its hash.

If the log can't be written, calls go on and a warning on stderr counts the lost events. What a config error leaves is in the log only if the config could be read and its `Audit` part is right.

## Configuration

A setting comes from a flag, or else from an environment variable `MEOWQUERY__Section__Key` (`MEOWQUERY__Defaults__MaxRows=100`, `MEOWQUERY__Sources__0__Host=…`), or else from the file. `${VAR}` and `${VAR:-default}` in a value are filled in from the environment. An unknown setting is an error. Relative paths start at the config file's folder.

| Setting | Default | |
|---|---|---|
| `Defaults.MaxRows` | 400 | Rows of a result, 0 for no limit |
| `Defaults.QueryTimeout` | 40 | Seconds, for a whole call |
| `Defaults.ConnectionTimeout` | 15 | Seconds |
| `MaxResponseChars` | 80000 | Characters of an answer |
| `ToolNameSuffix` | `auto` | `auto`: names end in the source's `Id` when there are several. `always`, `never` |
| `Sources[]` | required | See below |
| `Tools[]` | all three | `Name`, `Source`, `ReadOnly` (false), `MaxRows` |
| `Masking` | off | `Enabled`, `Presets`, `Rules`, `Exclude`, `HashSalt` |
| `Audit.Enabled` | true | |
| `Audit.Directory` | app data | |
| `Audit.RollingInterval` | `Day` | Or `None` |
| `Audit.MaxFileSizeMB` | 100 | A new file at this size |
| `Audit.RetainedFileCount` | 30 | Older files are deleted |
| `Audit.SqlText` | `full` | Or `hash-only` |

A source has an `Id` (at most 24 lower-case letters and digits, with single `_` or `-` between them), and may have a `Description` for the agent, `MaxRows` and `MaxPoolSize` (10). It says where to connect in one of three ways:

- **`Dsn`**: `sqlserver://user:${PASSWORD}@host:1433/database?encrypt=true&trustServerCertificate=true` or `postgres://user:${PASSWORD}@host:5432/database?sslmode=verify-full&sslrootcert=ca.pem&search_path=app`. A password written out must be percent-encoded, one from `${VAR}` not. For SQLite `sqlite:///C:/data/app.db`, or `sqlite:///./app.db` from the config file's folder.
- **Fields**: `Type` (`sqlserver`, `postgres`, `sqlite`), `Host`, `Port`, `Database`, `User`, `Password`. For SQL Server also `Authentication` (`sql`, `integrated`, `ntlm`), `Domain`, `Encrypt`, `TrustServerCertificate`, `InstanceName`, `ApplicationIntent`. For PostgreSQL also `SslMode` (`disable`, `require`, `verify-ca`, `verify-full`), `SslRootCert`, `SearchPath`. SQLite has only `Path`.
- **`ConnectionString`** with `Type`: the driver's own.

`meowquery --help` lists the flags. `--dsn` with `--id` replaces the config file for one source; put a DSN that holds a password in `MEOWQUERY_DSN` instead, since other programs can see the arguments. The log goes to stderr and has no SQL or data in it.

## Supported databases

| | Supported | Tested on |
|---|---|---|
| SQL Server | 2016 or later, Azure SQL | 2022, and LocalDB 2025 |
| PostgreSQL | 13 or later | 13 and 17 |
| SQLite | the version in the package, 3.x files | local files, WAL mode included |

Not supported: PgBouncer in transaction mode, since a call's settings belong to its session, and encrypted SQLite files. Not tested: `integrated` on a Windows machine in a domain, client certificates, managed PostgreSQL.

## Development

To install your own build, pack it and use `out` as the folder. If its version is the one installed, run `dotnet tool uninstall -g MeowQuery` first, because an update would keep the old one.

```
dotnet pack src/MeowQuery.Cli -c Release -o out
```

The integration tests need Docker. The projects run one at a time, because one of them measures the start-up time.

```
dotnet build -c Release
dotnet test --solution MeowQuery.slnx -c Release --max-parallel-test-modules 1
dotnet run --project src/MeowQuery.Cli -- --help
```

License: MIT. The package also carries other projects' libraries under their own licenses, listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
