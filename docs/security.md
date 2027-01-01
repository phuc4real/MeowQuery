# Security

[← README](../README.md)

MeowQuery's checks are guardrails. What protects the data is the login: give it only the rights it needs.

## Before you use real personal data

Results go into the agent's context. When in doubt, assume that a database holds personal data. Then:

1. Turn on [strict masking](masking.md), with a rule for every column that holds some.
2. Use a login that can't read those columns: column permissions, or views without them.

## Read-only mode

`ReadOnly` on a tool, or `--readonly` for all of them, refuses SQL that isn't known to be a read. The rest runs so that it can't leave anything behind:

| Database | How |
|---|---|
| SQL Server | in a transaction that is rolled back |
| PostgreSQL | in a `READ ONLY` transaction |
| SQLite | on a connection that can't write |

- **It is not a permission boundary.** Use a login that can only read wherever it matters. `--validate` [warns](configuration.md#checking-a-config) about one that may write.
- **Without `ReadOnly`, the agent can change data.** There is no confirmation in MeowQuery.
- **SQLite has no logins:** whoever can read the file sees all of it, and a tool without `ReadOnly` can `ATTACH` other files.

## Passwords

Passwords come from `${VAR}`. They are replaced by `***` in MeowQuery's messages, log and audit log.

## Audit log

On by default. One JSON line for each tool call, refused and failed ones included, and for each start, stop and wrong config. It has:

- when, which client, tool and source, and the client's own id of the call if it sends one (Claude Code does);
- the SQL and its hash;
- the outcome, how many rows, which columns were masked, how long it took.

It never has the results, nor search arguments.

**The SQL is stored without its values:** `WHERE phone = '0912345678'` becomes `WHERE phone = '?'`, numbers become `?`, and comments are left out. Text in double quotes stays, since it is a name to most databases. SQL that can't be read, such as one with an open quote, is stored as its hash only. `"SqlText"` changes this: `full` stores the SQL as it was sent, with any personal data in it, and `hash-only` only its hash.

The files are in `%LOCALAPPDATA%\MeowQuery\audit` (`~/.local/share/meowquery/audit` on Linux), named by UTC day. Two MeowQuery processes write to a file each. The [settings](configuration.md#settings) change the folder, the size and how many are kept.

If the log can't be written, calls go on and a warning on stderr counts the lost events. A config error is logged only if the config could be read and its `Audit` part is right.
