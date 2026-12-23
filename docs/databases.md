# Databases

[← README](../README.md)

| | Supported | Tested on |
|---|---|---|
| SQL Server | 2016 or later, Azure SQL | 2022, and LocalDB 2025 |
| PostgreSQL | 13 or later | 13 and 17 |
| SQLite | the version in the package, 3.x files | local files, WAL mode included |

**Not supported:** PgBouncer in transaction mode, since a call's settings belong to its session, and encrypted SQLite files.

**Not tested:** Azure SQL, strict masking on SQL Server older than 2022, `integrated` on a Windows machine in a domain, client certificates, managed PostgreSQL.

## SQL Server

- **`localhost` times out:** if the server listens on `127.0.0.1` only (a container published as `127.0.0.1:1433:1433`, an SSH tunnel), write `127.0.0.1`. On Windows the driver gets stuck on the IPv6 address.
- **Permissions that help:** `GRANT SHOWPLAN` for [`explain_sql`](tools.md#explain_sql), and `GRANT VIEW DEFINITION` for [masking](masking.md#good-to-know) of views.
- **Other ways to log in:** see [Authentication](authentication.md).

## SQLite

- **A missing file** is created by the first `execute_sql` of a tool that may write.
- **"A write was cut off and left a journal":** a program was killed, or MeowQuery stopped, during a large write. Nothing committed is lost, but a read-only tool can't undo the rest. Run any statement with an `execute_sql` that is not read-only, or open the file once in a program that may write.
- **WAL mode over a network path is not supported.** SQLite needs shared memory for it, so a reader can miss rows without an error. Use a local file, or another journal mode.
- **WAL mode on a read-only tool** can leave an empty `-wal` and a `-shm` file next to the database. In a folder where they can't be made, the database can't be read.
- **`analyze` of a large write** counts against `QueryTimeout`, and undoing it takes some seconds more.
