# Use with MeowHub

[← README](../README.md)

Add a "Local command (stdio)":

| Setting | Value |
|---|---|
| **Command** | The full path of the installed file, `%USERPROFILE%\.dotnet\tools\meowquery.exe` written out. Not `dnx`: it is a `.cmd`, and MeowHub refuses some characters in the arguments of those |
| **Arguments** | `--config` and the **absolute** path of the config file, since MeowHub starts it in your user folder. Never put a DSN there |
| **Secret environment variables** | Only the password, and a long random one |
| **Tool timeout** | 60 s for `execute_sql` and `explain_sql`. MeowHub's default is 30 s, and MeowQuery may take 55 s (15 s to connect, 40 s for the query) |

New tools start turned off in MeowHub.

## Secrets

MeowHub replaces every secret value in every result, so a short or common one (a user name, a port, a database name) damages the data and can break the JSON. User names, hosts and database names go in the config file. After an import from Claude Code, check which variables are ticked as secret.

## Several databases

Use one MeowQuery server for each, while they are few: MeowHub runs at most 8 local servers at once. Otherwise use one server with several sources and `"ToolNameSuffix": "always"`.

## When you change the config

Changes that alter a tool's definition are held until you approve them:

| Change | In MeowHub |
|---|---|
| `ReadOnly` turned off | held: the description and annotations change, and `explain_sql` gains `analyze` |
| `ReadOnly` turned on | breaking for `explain_sql`, which loses `analyze`; held for `execute_sql` |
| A source's `Id` or `Description` | held |
| `ToolNameSuffix`, a second source with `auto`, or an `Id` while names have a suffix | the tools get new names: the old ones are gone, the new ones start turned off |
| Masking turned on or off for a source | held: the description of `execute_sql` says that personal data is masked |
| Row limits, timeouts, passwords, which columns are masked, the masking mode, audit | none |
