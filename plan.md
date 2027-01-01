# Plan: MeowQuery v1.0 (Personal) and v1.1

> Builds v1.0 of `product.md` (PRD v1.0.12): §5.1 milestones M1–M5, the v1.0 parts of FR-1, FR-2, FR-4 to FR-12, §7, §8, §10, and the release acceptance in §11.2.
> Done when: M1–M3 are done and §11.2 is ticked (v1.0 release). M4 follows when its gate opens. M5 is optional.
> Starts from: an empty repo (only `product.md` and this file). The owner works part-time, about 10–15 h a week, next to MeowHub (D-21). Estimate for M1–M3: about 10–12 weeks (A-8).
> Status: drafted 2026-12-21. Rescoped the same day with the owner (PRD v1.0.3: D-21 to D-24). Decisions D1–D10 are defaults; the owner can overturn them. M1.0 done (2026-12-21). Updated 2026-12-22 for PRD v1.0.5 (S2 escape check, MeowHub `fac3957`, SQL Server first: D-25). M1 and M2 done, M3.1 and M3.2 done (2026-12-23). M3.3: README and MeowHub exit check done; §11.2 ticked, **v1.0.0 released** (2026-12-23). M4 built and used on a company server, version 1.0.1, also through MeowHub: **M4 done** (2026-12-23). **M5 done, v1.0.2 released** (2026-12-23). **v1.0.3 released** (2026-12-23), see the end of M5. **v1.1.0 released** (2026-12-24), **v1.2.0 released** (2026-12-29), see the end of this file.

## Facts this plan rests on (checked 2026-12-21 on this machine)

- **.NET SDKs installed:** 8.0.428, 10.0.405, 11.0.100. Without a `global.json` the build would pick SDK 11. MeowHub pins `10.0.405` with `rollForward: latestFeature`.
- **NuGet cache already has:** `ModelContextProtocol` 2.4.1 (MeowHub's version), `Microsoft.Data.SqlClient`, `Microsoft.Data.Sqlite`, `Npgsql`, `Testcontainers` (+ `.PostgreSql`), `xunit.v3`.
- **Docker (Kiri) runs:** Docker 27.5.1, Linux x86_64, 16 CPUs, 11.6 GB RAM. Images pulled and checked by running them:
  - `mcr.microsoft.com/mssql/server:2022-latest`: SQL Server 2022 CU28, 16.0.4335.5, Developer Edition. Ready for connections about 15 s after start. About 880 MB RAM. Reached from Windows through the mapped port with the local `sqlcmd` (SQL auth, `-C`).
  - `postgres:17` (17.12) and `postgres:13` (13.23, the minimum in A-5): ready in a few seconds, about 25–30 MB RAM each.
  - Git Bash rewrites `/opt/...` paths in `docker exec` arguments. Scripts set `MSYS_NO_PATHCONV=1`. Tests use Testcontainers, which doesn't go through a shell.
- **No database runs on the host itself:** there is no `MSSQLSERVER` service and no PostgreSQL service. The SQL Server client tools (`sqlcmd`, ODBC 17) are on `PATH`.
- **This machine is not domain-joined** (`PartOfDomain = False`), and the company SQL Server can't be reached from it today. So M4 (`integrated`, `ntlm`) is gated (D-22).
- **Some company databases hold real PII.** The databases the owner will test with hold none (D-24).
- **Remote:** `origin` = `github.com/phuc4real/MeowQuery`, so GitHub Actions is available for CI.
- **MeowHub:** `D:\Repository\MeowHub` at `72a99a7` (re-checked 2026-12-23). Its gateway behaviour is in PRD FR-12.1. Of the 4 findings sent on 2026-12-21, 3 are done: only likely secrets are ticked Secret on import; a test shows a timed-out call is cancelled at the server; the client name is sent in `_meta` as `meowhub/client`. The fourth, `_fields`, moved to MeowHub's M12, with a switch per server (O-7). Vault values are still masked at any length, so MH-1a's README guidance stays.

## Conventions

- **One slice = one or more commits that build and pass tests.** Each slice ends with a clean Release build (no warnings, `TreatWarningsAsErrors`), every test passing, and its checklist ticked here with a "Done (date)" note.
- **The PRD wins.** If code needs to differ from the PRD, change the PRD first (new revision row), then the code.
- **Each milestone is usable on its own.** At the end of M1 the owner uses MeowQuery through MeowHub on their own dev databases. Nothing in a later milestone is needed for that.
- **stdout is the protocol only.** No `Console.Write` in `src/`; a banned-API analyzer enforces it from M1.1.
- **No database I/O at startup** (MH-2). A test starts MeowQuery with every source unreachable.
- **Secrets:** passwords never reach a log, an exception message, the audit or a result. Every connection string goes through one `Redactor` before it is shown.
- **Test databases come from Testcontainers on Kiri** (D-23), never from a company server. Test passwords are random per run.
- **No real PII, ever** (D-24): only seed data written by the tests or the owner's own fake data.

## Decisions (defaults; the owner can overturn)

| # | Question | Default |
|---|---|---|
| D1 | Build setup | `global.json` pins `10.0.405` (`rollForward: latestFeature`), as MeowHub does. `Directory.Build.props`: net10.0, nullable, `TreatWarningsAsErrors`, deterministic. Central Package Management (`Directory.Packages.props`). `.editorconfig`. Solution in `.slnx` format, as MeowHub. |
| D2 | MCP SDK | `ModelContextProtocol` **2.4.1** (same as MeowHub; MH-12). Tools go through **custom `tools/list` and `tools/call` handlers**, not `[McpServerTool]` attributes, because names, schemas, order and annotations depend on the config (FR-2.2, FR-2.6). **Confirmed by S1.** stdin goes through `WithStreamServerTransport` with an end-of-input wrapper, because the SDK's stdio transport doesn't stop a running call when stdin closes (S1). |
| D3 | CLI parsing | `System.CommandLine` 2.x (MIT). |
| D4 | Logging | `Microsoft.Extensions.Logging` console provider with `LogToStandardErrorThreshold = Trace`, so every level goes to stderr. Single-line format, no scopes, no colours. The `ModelContextProtocol` category is held at `Warning` whatever `--log-level` says, since the SDK writes whole messages (SQL, results) at `Trace` (S1, MH-11). |
| D5 | JSON | `System.Text.Json` with source generation. Results are written row by row with `Utf8JsonWriter`, so the 80,000-character cap is checked before the next row is written (FR-4.4). |
| D6 | Tests | xUnit v3. Testcontainers on Kiri: `mcr.microsoft.com/mssql/server:2022-latest`, `postgres:13` (the minimum) and `postgres:17` (the latest). One container per engine per test run (a shared fixture), one database per test class, so the run stays fast. An env var (`MEOWQUERY_TEST_MSSQL`, `MEOWQUERY_TEST_PG`) can point at an existing server instead. |
| D7 | Token gate | `Microsoft.ML.Tokenizers` with the `cl100k_base` data package (MIT), in a test that counts the `tools/list` JSON for one source. G2 names cl100k_base. |
| D8 | SQL lexer | Hand-written, one lexer with per-dialect rules (A-7): strings (`'…'`, `N'…'`, `E'…'`), quoted identifiers (`"…"`, `[…]`), comments (`--`, `/* */`, nested on PostgreSQL), PostgreSQL `$tag$`. T-SQL and PostgreSQL rules in M1; SQLite rules in M5. |
| D9 | CI | GitHub Actions on `ubuntu-latest` only: build, every test with SQL Server and PostgreSQL containers, token gate, license check, `dotnet list package --vulnerable`. A Windows job comes back with the team pilot (§5.1). Windows-only behaviour (`ntlm`) is tested by hand on the owner's machine in M4. |
| D10 | Packaging | A .NET tool package (id `MeowQuery`, command `meowquery`, portable: see M1.5), packed into a local folder feed and installed with `dotnet tool install -g --add-source`. MeowHub's entry points at the installed `meowquery.exe` (MH-1). No NuGet publishing in v1.0. |

## Questions for the owner

| # | Question | Needed by |
|---|---|---|
| Q1 | ~~**M4 gate:** when can the laptop reach the company SQL Server with an AD account (VPN, office network)? And which database there is confirmed to hold no real PII?~~ **Answered (2026-12-23):** reached, and the owner confirmed that the database used holds none. See M4. | When M4 starts |
| Q2 | ~~**First real use after M1:** which dev database, and roughly how large?~~ **Answered (owner, 2026-12-22):** SQL Server (D-25), a local test database `kiri` on Kiri with fake data (~240k rows) instead of a dev database. See M1.5. | M1.5 |

## Not in this plan

- **Moved to later by D-27** (§5.4): DB classification (FR-10.6), custom tools (FR-3), the audit extension `fail-closed` (FR-11.4). `redact-literals` came in 1.2.0. The rest of v1.1 is built, see the end of this file.
- **Later, on demand** (§5.1, §5.4): team pilot, NuGet publishing, binaries, SBOM, MCP registry, Cursor and VS Code checks, Windows CI, `health_check`, SSH tunnel, hot reload, OpenTelemetry, Docker image, NTLM off Windows, HTTP.
- **MeowHub's side** of the findings (its backlog).

## Milestones and slices

| Slice | Milestone | Covers | Done when | Estimate (part-time) |
|---|---|---|---|---|
| M1.0 | M1 | Spikes S1, S2 | `docs/spikes/` written; D2 confirmed | ~1 week |
| M1.1 | M1 | Skeleton, config, CLI, MCP over stdio | `initialize` + `tools/list` in ≤ 1 s with every database down; stdout pure; stdin EOF → exit 0 in < 1 s | ~1.5 weeks |
| M1.2 | M1 | Lexer, classifier, formatter, errors (no database) | Unit tests for T-SQL and PostgreSQL dialects, the classifier and every formatter cap pass | ~1 week |
| M1.3 | M1 | SQL Server (`sql` auth) | FR-2.3, FR-2.4, FR-4 AC pass on SQL Server; SQL Server corpus has zero writes | ~1.5 weeks |
| M1.4 | M1 | PostgreSQL | The same on PostgreSQL 13 and 17 | ~1 week |
| M1.5 | M1 | MeowHub, first real use | The MeowHub host test passes; the owner uses MeowQuery through MeowHub on their own dev database | ~0.5 week |
| M2 | M2 | `explain_sql` | FR-2.5 AC pass on SQL Server and PostgreSQL | ~2 weeks |
| M3.1 | M3 | Masking | FR-10 v1.0 AC pass | ~1 week |
| M3.2 | M3 | Audit | FR-11 v1.0 AC pass | ~1 week |
| M3.3 | M3 | Docs, packaging, exit check, release | README complete; FR-12 AC pass, manual exit check included; §11.2 ticked; `v1.0.0` tagged | ~1 week |
| M4 | M4 (gated) | `integrated`, `ntlm` | FR-1.5, FR-1.6 AC pass against the company SQL Server | 1–2 weeks once the gate opens |
| M5 | M5 (optional) | SQLite, `--demo` | FR-1, FR-2, FR-4 AC pass on SQLite; FR-8 AC passes | ~2 weeks |

**Checkpoint:** if M1 isn't done after 8 weeks, cut per PRD §13.5, PostgreSQL first.

### M1.0: Spikes

Each spike writes `docs/spikes/<name>.md`: what was tried, what happened, the decision.

- [x] **S1 MCP SDK 2.4.1 server.**
  - Custom `ListToolsHandler` and `CallToolHandler` with a config-built tool list: names, order, `inputSchema` and annotations come out exactly as built (FR-2.6).
  - `notifications/cancelled` reaches the handler's `CancellationToken`.
  - stdin EOF: how the host sees it, and the time to exit with code 0 after flushing a file (FR-6, < 1 s). Ctrl+C and SIGTERM take the same path.
  - Negotiated protocol with an SDK 2.4.1 client (`2026-07-28`) and with a `2025-11-25` client.
  - Time from process start to the `initialize` answer: JIT, and ReadyToRun as an installed tool (≤ 1 s, §8).
  - Nothing but JSON-RPC on stdout, also when the host fails to start.
- [x] **S2 SQL Server read-only layer 2** (container). Which statements fail inside `BEGIN TRAN … ROLLBACK` (`CREATE DATABASE`, `BACKUP`, `ALTER DATABASE`, full-text DDL…), with which errors. What persists after the rollback (identity, sequences). Whether `ApplicationIntent=ReadOnly` changes anything without an availability group. Feeds the SQL Server corpus (R-1).

Done (2026-12-21), details in `docs/spikes/s1-mcp-sdk.md` and `docs/spikes/s2-sqlserver-readonly.md`. Spike code in `spikes/`.
- **S1:** custom handlers list tools exactly as built, byte-identical across starts. `notifications/cancelled` reaches the call's token. A `2025-11-25` client is answered with that version, and an SDK 2.4.1 client gets `2026-07-28`. stdout stays pure; a config error writes nothing there. Start to `initialize` answer: ~310 ms JIT, ~220–250 ms ReadyToRun.
  - **Found:** with `WithStdioServerTransport`, closing stdin during a call neither cancels the call nor ends the process, so MeowHub would kill it after 2 s (FR-6 fails). Fixed in the spike with an end-of-input wrapper on stdin, a stop token linked into every call, and `StopApplication()`: the process exits by itself with code 0 in ~38 ms, the call cancelled and the journal flushed. Ctrl+C and SIGTERM were not run (checked by hand in M1.1).
- **S2:** a `COMMIT` or `ROLLBACK` inside the user's SQL escapes layer 2 and what follows is saved. `DBCC FREEPROCCACHE`/`DROPCLEANBUFFERS` and `CHECKPOINT` act outside the transaction. `CREATE/ALTER DATABASE`, `BACKUP`, `RECONFIGURE` and `KILL` refuse to run in a transaction. `ApplicationIntent=ReadOnly` does nothing without an AG. Identity values stay used. Written into PRD v1.0.4 (FR-4.1).
  - **Second part (2026-12-22):** `@@TRANCOUNT` alone misses `COMMIT; …; BEGIN TRAN` and also reads 0 after ordinary errors that roll back. Comparing `CURRENT_TRANSACTION_ID()` before and after the batch saw every escape tried, as `sa` and as a `db_datareader` login. PRD v1.0.5 has the rule. The first part, run again, gave the same results.
- **Also found:** `Microsoft.Data.SqlClient` 7.0.1 brings `System.Security.Cryptography.Pkcs` 9.0.13, which has known vulnerabilities (GHSA-846f-f764-76mx high, GHSA-2fmv-rv2c-59x7 moderate). M1.1 pins a patched version through Central Package Management (transitive pinning).

### M1.1: Skeleton, config, CLI, MCP over stdio

- [x] Pin `System.Security.Cryptography.Pkcs` to a patched version (S2) and keep `dotnet list package --vulnerable --include-transitive` clean in CI.
- [x] Layout of PRD §9.1: `src/MeowQuery.Cli`, `MeowQuery.Core`, `MeowQuery.Connectors.SqlServer`, `MeowQuery.Connectors.PostgreSql` (SQLite's project comes with M5). `tests/MeowQuery.Core.Tests`, `MeowQuery.Integration.Tests`, `MeowQuery.Corpus`, `MeowQuery.Protocol.Tests` (process-level tests through an SDK client). D1 build files. `LICENSE` (MIT). `README.md` stub. `.gitignore`. CI workflow (D9), green on the empty solution.
- [x] **Config model** (FR-5): `Defaults`, `Sources[]`, `Tools[]`, `ToolNameSuffix`, `MaxResponseChars`, `Masking`, `Audit`.
  - JSON file through `IConfiguration`, `MEOWQUERY__Section__Key` env vars, CLI flags on top (FR-5.2).
  - `${VAR}` and `${VAR:-default}` in every string; an unset variable fails startup and names it (FR-5.3).
  - Validation reports every error together (FR-5.4): schema, enums, ranges, references (`Tools[].Source`), unique names, the FR-2.2 `Id` rule (≤ 24 characters, the pattern, unique without regard to case), `ToolNameSuffix: never` with 2+ sources, `ntlm` off Windows, missing `ntlm` fields.
  - Source forms: `Dsn`, `ConnectionString` + `Type`, discrete fields (FR-1.1). DSN parsing for `sqlserver://`, `postgres://` and `postgresql://` (FR-1.2). A DSN and fields that disagree fail startup with both values, passwords redacted (FR-1.7). `integrated` and `ntlm` are parsed and validated now, and refused at connect time until M4 with a clear message.
  - Relative paths (`Audit.Directory`) resolve against the config file's folder (FR-11.3).
  - `Redactor`: a DSN or connection string with every password replaced.
- [x] **CLI** (FR-7): every flag with its env var, `--help`, `--version`. `--dsn` + `--id` (default `default`), refused together with `--config`. `--validate` checks config here; connectivity is added with each connector.
- [x] **Logging** (D4) to stderr. A config error exits non-zero with the reasons on stderr and nothing on stdout.
- [x] **`ToolRegistry`** (FR-2.1, FR-2.2, FR-2.6, §7): 3 default tools per source, or only the source's `Tools[]` entries. Naming by `ToolNameSuffix`. Fixed order: sources in config order, then `execute_sql`, `search_objects`, `explain_sql`. Annotations from `ReadOnly` (MH-9). `analyze` only on writable `explain_sql`. Descriptions with no tunable values; source `Description` cut at 200 characters.
- [x] **MCP host** (D2): stdio transport, the custom handlers, a dispatcher that answers `INTERNAL_ERROR` ("not built yet") for tools that aren't built. One text block per result, `isError` on failure (FR-9.1).
- [x] **Graceful stop** (FR-6), as S1 found it must be done: stdin through an end-of-input wrapper given to `WithStreamServerTransport`; at end of input an app-wide stop token is cancelled and `StopApplication()` is called; every call's token is linked to the stop token; `ApplicationStopping` also cancels it (Ctrl+C, SIGTERM); `HostOptions.ShutdownTimeout` 1 s. The call handler catches cancellation and returns a result, so no stack trace reaches stderr. In-flight work is cancelled, the audit flushed (a no-op until M3.2), connections closed, exit 0 within 1 s. Ctrl+C checked by hand from a terminal.
- Tests:
  - Config: interpolation, precedence, each validation error, the `Id` rule, DSN parsing per engine, conflicts, redaction (no password in any message).
  - Registry: names for 1 and 2 sources under `auto`, `always`, `never`. The same config gives a byte-identical `tools/list` across two starts.
  - Token gate (D7): the 3 tools of one source ≤ 400 tokens.
  - Protocol (process-level): `initialize` + `tools/list` with every source unreachable; time to `initialize` (≤ 1 s, Release); only JSON-RPC on stdout, also on a config error; stdin close → exit 0 in < 1 s.

Done (2026-12-22). 126 tests pass on Windows.
- **Measured:** start to the `initialize` answer: median ~750 ms JIT, ~600 ms ReadyToRun (8 runs each, idle machine; the S1 spike took ~615 ms the same day). Under a heavily loaded machine it took up to 2.6 s, so the startup test runs alone, after the others. The 3 tools cost 319 tokens.
- **Stop:** end of input during a call < 1 s (in-process test, with a call that never ends). Ctrl+Break on Windows: code 0 in 30 ms. SIGTERM and SIGINT in a Linux container: code 0. Ctrl+C typed in a Windows terminal was not tried; it takes the same path as Ctrl+Break.
- **Changed from the plan:** `MeowQuery.Integration.Tests` and `MeowQuery.Corpus` come with M1.3, when they have tests. The connector projects hold only their package references until M1.3 and M1.4. xUnit v3 4.x needs Microsoft Testing Platform on SDK 10 (`global.json`), so the command is `dotnet test --solution MeowQuery.slnx`. The license check ignores `Microsoft.Data.SqlClient.SNI.runtime` (Microsoft's own redistributable license).
- **Code review before the commit:** 10 findings, all fixed. The code ones have a test, except the environment with names that differ only in case, which was checked by hand. Passwords could reach stderr in three ways (one variable for user and password, Npgsql's other password keys, a DSN given without `--dsn`); an empty `ReadOnly` made a tool writable; a call slow to cancel held up the stop, and is now left behind after 0.5 s.
- **For M1.3:** a call left behind at a stop still has its connection open. The process exit closes it, and the server rolls back.
- **Left as it is:** when a client cancels a call, the SDK logs one warning line with a stack trace on stderr, because it can't send the answer. It holds no SQL and no data.
- **For M1.3:** masking configured but not built only logs a warning. M1.3 makes it refuse to start until M3.1 (decided by the owner, 2026-12-22).

### M1.2: Lexer, classifier, formatter, errors

No database in this slice: everything is unit-tested, so M1.3 and M1.4 only add the engines.

- [x] **Lexer and splitter** (D8, FR-2.3): T-SQL and PostgreSQL rules. `;` splitting that respects strings, identifiers, comments and `$tag$`. A line holding only `GO` (any case) in T-SQL gives `VALIDATION_ERROR` and nothing runs.
- [x] **Classifier, layer 1** (FR-4.1): the allow-list per statement; data-modifying CTEs; `SELECT … INTO`; `EXEC`/`CALL` except allow-listed system procedures; session `SET`; `COPY … FROM`. Transaction control (`BEGIN`/`COMMIT`/`ROLLBACK`/`SAVE TRAN`, `SET IMPLICIT_TRANSACTIONS`) only on writable tools (FR-2.3). On SQL Server this is the only barrier against `COMMIT`-based escapes (S2).
- [x] **`ResultFormatter`** (FR-4.4, FR-9.1): envelope; compact rows under one `columns`; duplicate names get `_1`, `_2`; cells over 4,000 characters shortened with the marker; binary as `<binary:N bytes>`; stop before the row that would pass `MaxResponseChars` (`truncated_reason: "size"`); `"max_rows"` from the probe. Always valid JSON. Dates in ISO 8601; decimals as strings when a JSON number would lose precision; GUIDs as strings. Driven by a `DbDataReader` so tests can use a fake one.
- [x] **Errors** (FR-9.2): one mapping from failures to codes; `INTERNAL_ERROR` keeps details on stderr only.
- Tests: lexer and splitter per dialect; classifier cases (the start of the corpus); formatter caps (400 rows × 50 columns stays under 80,000 characters with `"size"` and valid JSON; the 1,000-row probe; the cell marker; duplicate names).

Done (2026-12-22). 554 tests pass on Windows.
- **Asked the servers first** (SQL Server 2022, PostgreSQL 17, scratch containers): how they cut `1INSERT`, `0x1FINSERT`, NUL, U+200B, CR after `--`, nested comments, `E'…'` going on over a line break, `$tag$` with a no-break space. The lexer follows their answers. Comments nest on SQL Server too, not only on PostgreSQL.
- **Found:** `sp_help*` as a pattern was a hole: a user's procedure `sp_help_mine` ran and wrote. Now a list of exact names (PRD v1.0.7).
- **Corpus started** in `tests/corpus/`: 171 refused cases for SQL Server, 124 for PostgreSQL, plus the allowed ones. M1.3 and M1.4 run them on the engines and take each to 200.
- **Fuzzed against real servers** (50 s, throwaway script): about 2.9 million random strings, about 49,000 accepted by the classifier and run in autocommit; none wrote a row. 494 of the refused ones that were run as a control did write.
- **Review before the commit (Tanya):** 5 blockers, all fixed and tested. Three got past the classifier, and the first fuzz run could not have found them, for lack of the right pieces: `sp_help 't' SELECT NEXT VALUE FOR s`, `EXPLAIN (U&"\0061nalyze") …`, and a write after `SEARCH`/`CYCLE` in a `WITH`. The others: a message arriving between rows could drop the whole result set, and a `DECLARE` that is not the first word was cut from its variables' uses.
- **Fuzzed again** (45 s) with those pieces, watching rows, sequences and advisory locks: no change by an accepted statement. A weaker run than the first: about 26,000 accepted, 3,200 of them ran without an error, and only 14 control statements changed something.
- `ResultFormatter`, `SqlScript` and `ToolResponse.From` are ready but not used by a tool yet.

### M1.3: SQL Server (`sql` auth)

- [x] `Masking.Enabled: true` refuses to start until M3.1 (PRD FR-10.4), before any tool returns rows.
- [x] Cells read by type where `GetValue` fails or loses something: `hierarchyid`, `geography`, `geometry` (M1.2 shows `<unreadable: …>`).
- [x] Connector on `Microsoft.Data.SqlClient`: `sql` auth; `encrypt`, `trustServerCertificate`, `instanceName`, `applicationIntent` from the DSN; `MaxPoolSize`. Connections open on first use. A failure gives `SOURCE_UNAVAILABLE` with the source id, reason and redacted DSN, and the next call tries again (FR-1.4). Engine version check on first connect (2016+, A-5).
- [x] **`execute_sql`**: statements in order; the `MaxRows + 1` probe, then cancel (FR-4.2); `QueryTimeout` through the token (FR-4.3); on `TIMEOUT` the command is cancelled and the connection discarded; MCP cancellation reaches `DbCommand.Cancel()` (FR-6). `PRINT` and info messages go into `messages`.
- [x] **Layer 2**: an explicit transaction that is always rolled back. The escape check of FR-4.1: `CURRENT_TRANSACTION_ID()` and `@@TRANCOUNT` before and after the batch on the same connection. An id that changed gives `READONLY_VIOLATION`, except after an error with `@@TRANCOUNT` 0, where the database's own error is returned. The connection is discarded in both cases. Tested below layer 1 (the classifier bypassed) with the S2 cases, including a failed conversion that must not be reported as a violation.
- [x] **`search_objects`** (FR-2.4): `sys.*` catalogs, `MS_Description`, `sys.partitions`; every `object_type` and `detail_level`; `pattern` (LIKE, case-insensitive), `schema`, `table`, `limit` ≤ 1000.
- [x] `--validate` opens each SQL Server source.
- [x] **Corpus**: data-driven cases (`sql`, engine, expected `blocked` / `allowed`), ≥ 200 for SQL Server, run against the container (FR-4 AC). It includes every escape S2 found (`COMMIT`/`ROLLBACK` then DML, `EXEC('…')`, `sp_executesql`, `DBCC`, `CHECKPOINT`, `SHUTDOWN`) with case, comment and Unicode variants.
- Tests: FR-2.3, FR-2.4 and FR-4 AC on SQL Server; `GO` rejection; `SOURCE_UNAVAILABLE` with the container stopped, then success after it starts; a wrong password gives `SOURCE_UNAVAILABLE` and no password anywhere (logs grep); cancelling a long query (`WAITFOR DELAY`) ends it on the server (`sys.dm_exec_requests`).

Done (2026-12-22). 646 tests pass on Windows, against SQL Server 2022 in a container.
- **Works through the built program:** `execute_sql` and `search_objects` with `sql` auth, `--validate`. Closing stdin during a `WAITFOR` ends the process in < 1 s and the query on the server.
- **Corpus:** 213 refused cases, each called as a read-only tool; nothing in the database changed. Of the 33 allowed ones 29 ran; the other 4 name tables or a plan that don't exist.
- **Layer 2 alone** (classifier left out): every S2 case is rolled back or reported as `READONLY_VIOLATION`, and ordinary errors are not.
- **Found in SqlClient's pool, both fixed:** after a failed connection the pool repeats the error for some seconds without trying again; a call that failed inside `BEGIN TRAN` left its locks in the database while the connection waited in the pool.
- **Review before the commit (Tanya):** 4 blockers, each reproduced by a test and fixed. The row limit cancelled a `SELECT` inside the user's transaction, which with `XACT_ABORT ON` undid the first half and kept the second. A successful call could leave locks or `EXECUTE AS` in the pool. A raw `ConnectionString` the driver refuses crashed `--validate`; now it is a config error (exit 2). XML and spatial indexes were missing from `search_objects`.
- **Not tested:** SQL Server 2016–2019, Azure SQL, named instances, `encrypt=true` with a checked certificate.
- **Left for later:** recording an escape waits for the audit (M3.2). A raw `ConnectionString` with `Integrated Security` is passed on as it is, untested until M4. A cell is read whole before it is shortened, so a value of hundreds of MB costs that much memory.

### M1.4: PostgreSQL

- [x] Npgsql's own SQL rewriting is turned off (`Npgsql.EnableSqlRewriting`): it cuts statements with a lexer of its own, which reads some strings differently from the server. `standard_conforming_strings` is set to `on` for each connection, since the lexer relies on it.
- [x] Cells read by type: `numeric` beyond .NET's decimal and `NaN`, `interval` with months, arrays with `NULL`, dates before Christ, `timetz` (gets a made-up date today), and `infinity` (shown as year 9999 today).
- [x] Connector on `Npgsql`: `postgres://` and `postgresql://`; the four `sslmode` values (FR-1.2); `sslrootcert`; `search_path`.
- [x] Layer 2: `BEGIN TRANSACTION READ ONLY` per statement; `statement_timeout` for the session (FR-4.3). `NOTICE`s go into `messages`.
- [x] `search_objects`: `pg_catalog`, `obj_description` / `col_description`, `reltuples`.
- [x] Corpus: ≥ 200 PostgreSQL cases, including `$tag$` and nested comments.
- Tests: M1.3's list on PostgreSQL 13 and 17; each `sslmode` against a container with TLS turned on; cancellation seen in `pg_stat_activity`.

Done (2026-12-22), on PostgreSQL 13 and 17 in containers with TLS.
- **Corpus:** 225 refused cases, each called as a read-only tool; nothing in the database changed. **Layer 2 alone** (classifier left out) stopped every write tried, including `COMMIT; …`, `SET TRANSACTION READ WRITE; …`, a function that writes and a `DO` block.
- **TLS:** the four `sslmode` values with the right CA, another CA, none, a missing file, and a host name that isn't in the certificate.
- **Cancelling** a call ends its query on the server in < 0.2 s. A server that ended the pool's idle sessions, as a restart does, goes unnoticed by the next call.
- **Found:** Npgsql resets a pooled connection only when it is used again, so locks would stay; the rule of M1.3 (a call that writes closes its connection) covers it. After some errors, such as a `$1` with no value, Npgsql closes the connection itself.
- **Review (Tanya):** 5 blockers in M1.4, each reproduced by a test and fixed. A `SELECT` that writes through a view or an operator was undone at the row limit, with `success: true`. With the server's warnings off, a committed transaction was reported as rolled back. Arrays of a type made after the first connection came as text. PostgreSQL 13 gave `row_count` 0 for a table never analyzed. The tests ran with Npgsql's SQL rewriting on.
- **A gap from M1.2**, found by the same review: built-in functions that act outside a read-only transaction, such as `pg_copy_physical_replication_slot`. The list was compared with all volatile built-in functions of 13 and 17.
- **Not supported:** PgBouncer in transaction mode, since the settings of a call belong to its session.
- **Not tested:** client certificates, `.pgpass`, managed services (Azure, RDS).

### M1.5: MeowHub and first real use

- [x] **MeowHub host test** (§10): an SDK 2.4.x client hosts MeowQuery as MeowHub does: its own `Process`, `ClientInfo` "MeowHub", a 30 s call timeout with cancellation, stdin close then 2 s grace then kill, definitions identical across restarts, a password passed as an env var appearing in no output. It also checks PRD O-5 on MeowQuery's side: after the timeout the query is gone from the database.
- [x] Packed as a local tool (D10): `dotnet pack src/MeowQuery.Cli -c Release -o <folder>`, then `dotnet tool install -g MeowQuery --source <folder>`.
- [x] Added to MeowHub as "Local command (stdio)" with the full-path exe and `--config` (MH-1, MH-1a), on the owner's own dev database (Q2).
- [x] **M1 done when:** the owner asks Claude Code, through MeowHub, about that database's schema and data, and the calls work. Notes from that use go into this file.

Host test and package done (2026-12-22).
- **Host test:** SQL Server and PostgreSQL. The host gives up after 30 s and the query is gone from the server in < 0.3 s. Definitions are the same after a restart, the process ends by itself within the 2 s, and the password is in no output at log level `Trace`.
- **Package:** portable, without ReadyToRun (D10 changed). A package per platform installs a `meowquery.cmd`, and MeowHub needs an `.exe`. Start-up of the installed tool: median 482 ms, against 367 ms with ReadyToRun.
- **Found with the installed tool:** SqlClient on Windows times out on `localhost` when the server listens on `127.0.0.1` only; its `IP Address Preference` does not help. In the README.

First real use done (2026-12-22). **M1 is done.**
- **Database (Q2):** the owner chose a local test database instead of a dev database: SQL Server 2022 in a container on Kiri, database `kiri`, fake shop data (4 schemas, 11 tables, ~240k rows, views, a function, a procedure, a trigger, a sequence, `MS_Description`, and `geography`, `hierarchyid`, JSON, binary and long-text columns). Login `meowquery_ro` with `db_datareader`, `VIEW DEFINITION` and `SHOWPLAN`. Seed script and config kept outside the repo.
- **Before MeowHub,** with the installed tool 0.1.0: `--validate` connected; `tools/list` gave `execute_sql` (read-only) and `search_objects`; a query through a view and the odd types came back as valid JSON (`<geography: …>`, `<binary:N bytes>`, `<hierarchyid: …>`); `DELETE` gave `READONLY_VIOLATION`; stderr showed only the redacted DSN.
- **Through MeowHub:** added as "Local command (stdio)" with the full-path `meowquery.exe` and `--config <absolute path>`, only the password in `secretEnv`, a 60 s timeout on `execute_sql` (MH-6), both tools turned on and written to Claude Code. The owner asked Claude Code about the database through MeowHub and the results were correct.

### M2: `explain_sql`

- [x] **S3 explain mechanics** (`docs/spikes/s3-explain.md`, `spikes/S3.ExplainMechanics`): what runs under `SHOWPLAN_XML` and `EXPLAIN`, what `STATISTICS XML` and `EXPLAIN ANALYZE` give in a rolled-back transaction, the permissions each needs, and whether SHOWPLAN leaks through the pool. SQL Server 2022, PostgreSQL 13 and 17.
- **Decisions (owner, 2026-12-22):** an estimated plan may be asked for a write (`INSERT`/`UPDATE`/`DELETE`/`MERGE`) on any tool, read-only included, since nothing runs (S3: nothing did, transaction control and `SET` included); layer 2 and the escape check still apply. `explain_sql` takes exactly one `SELECT`/`WITH`/`INSERT`/`UPDATE`/`DELETE`/`MERGE` statement in both modes; anything else is `VALIDATION_ERROR`.
- [x] Estimated plans (FR-2.5): `SET SHOWPLAN_XML ON` and `EXPLAIN (FORMAT JSON)` inside layer 2 (`READ ONLY` on PostgreSQL); never executes. On SQL Server the escape check runs after `SHOWPLAN_XML OFF` (S3: with it on, the check's `SELECT` returns a plan).
- [x] `analyze = true`: only on writable tools (`READONLY_VIOLATION` otherwise); exactly one `SELECT`/`WITH`/`INSERT`/`UPDATE`/`DELETE`/`MERGE`; the rolled-back transaction per engine; rows discarded; `QueryTimeout` applies.
- [x] Large plans (FR-2.5): whole up to `MaxResponseChars`; above that, JSON plans cut at a node boundary, XML plans cut as text, `truncated_reason: "size"`.
- [x] SQL Server: every plan result set of a statement goes into `plan`, in order (S3: a trigger adds its own). Error 262 tells to `GRANT SHOWPLAN`; 229 / 42501 on a plan of a write say the login needs that right even for a plan. README: `GRANT SHOWPLAN` for SQL Server logins.
- Tests: FR-2.5 AC on SQL Server and PostgreSQL; row counts before and after for `analyze = false`, writes included; data unchanged after `UPDATE`/`DELETE` with `analyze = true`; a plan larger than the cap (forced small `MaxResponseChars`); the S3 cases (transaction control and `SET` under SHOWPLAN, a throwing `INSTEAD OF` trigger, a login without SHOWPLAN, `$1` on PostgreSQL).
- Manual: on the `kiri` test database, with a second login that may write for `analyze`.

Built (2026-12-22). **M2 is done** (2026-12-23).
- **Classifier for explain_sql** (`ReadOnlyCheck.CheckExplain`): the statement must start with one of the six words. In T-SQL, which needs no `;` between statements, no word may follow that could end the transaction or act outside it (`COMMIT`, `ROLLBACK`, `BEGIN`, `EXEC`, `DECLARE`, `DBCC`, `CHECKPOINT`, `OPENROWSET`…); `SET` only after an `UPDATE`. A second write hidden after the first is allowed: it runs, if at all, inside the rolled-back transaction. On PostgreSQL the functions that act outside a transaction are refused, `nextval` excepted (a documented side effect).
- **Output:** a PostgreSQL plan goes into `plan` as JSON, not as a string of JSON, which would escape every quote for nothing (a change from PRD §7.3's `"plan": "..."`). Several SQL Server plans are joined with a line break. A cut JSON plan loses its last, deepest nodes first, and each parent that lost some gets `"Plans Omitted": n`. Messages (`PRINT`, `NOTICE`) give way to the plan.
- **Found:** SQL Server refuses a `MERGE` without its `;` (error 10713), and the split takes the `;` away, so `MERGE` failed in `execute_sql` too since M1.3. Each statement is now sent with a `;`. Regression test added.
- **Found in the tests:** a check of state that counts the server's logins or roles fails now and then while another test class makes one. The explain tests check their own database only, and the permission checks went into the existing tests that already make a login.
- **Tests:** 992, all passing (Core 743 with the new explain cases; SQL Server and PostgreSQL 13 and 17 integration).
- **Manual, on `kiri`** (`dotnet run`, a second login `meowquery_rw` with `db_datawriter` and SHOWPLAN): an estimated plan of a three-table aggregate (13 KB); `UPDATE` on the read-only login gives 229 with the advice; `analyze` on the read-only tool gives `READONLY_VIOLATION`; `analyze` of an `UPDATE` on the writable login gives the actual plan and the counts are unchanged afterwards; a `DELETE` stopped by the `INSTEAD OF` trigger gives the database's error and the row is still there.
- **Through MeowHub** (2026-12-23): the tool reinstalled, `explain_sql` (read-only) added to the `kiri` config, turned on in MeowHub with a 60 s timeout (MH-6). The owner used it from Claude Code through MeowHub and the plans were right.

### M3.1: Masking

- [x] **`MaskingEngine`** (FR-10, v1.0): `Rules[]` with globs, most specific wins; the `pii` preset (FR-10.2 table; names compared ignoring case, `_`, `-` and spaces); `Exclude[]`; strategies `full`, `partial`, `email`, `hash` (HMAC-SHA256 with `HashSalt`), `null`, `redact-type`. Columns resolved through `GetColumnSchema()`, with the name/alias fallback. `search_objects` at `full` marks `masked: true`. Startup notice (FR-10.4).
- Tests: FR-10 v1.0 AC on SQL Server and PostgreSQL fixtures (one column per category, fake data); masking adds ≤ 10% latency (recorded here).

Built (2026-12-23).
- **Spike S4** (`docs/spikes/s4-column-origin.md`): `GetColumnSchema()` alone names no table on either engine, so SQL Server is asked with `sys.dm_exec_describe_first_result_set`, and on PostgreSQL the ids that come with the result are looked up.
- **Latency**, 300 calls each way of `SELECT *` on 1,000 rows × 20 columns (4 masked), scratch containers, median: PostgreSQL 13 4.87 → 5.17 ms (+6%), PostgreSQL 17 4.84 → 5.22 ms (+8%), **SQL Server 5.59 → 6.88 ms (+23%): over the limit, accepted by the owner (D-26).** The extra 1.3 ms is the round trip that asks for the origins, not the masking, so it weighs less on a slower query. Keeping the answers per SQL text would pass the test but hardly help an agent, which seldom sends the same SQL twice, and could be out of date after a schema change. A test marked explicit (`*MaskingTests.Latency`) instead of BenchmarkDotNet: it needs the containers anyway.
- PostgreSQL's first call to a table pays about 55 ms for the second connection of the lookup, then nothing for a minute.
- **Found:** `UPDATE …; SELECT @@ROWCOUNT` always gave 1 on SQL Server since M1.3, because the check for an open transaction ran in between. Fixed for tools that may write. On a read-only tool the escape check can't be left out, so there it stays 1 (README).
- **Found:** stderr has the console's code page on Windows, so the notice's dash came out broken. The notice is ASCII now.

### M3.2: Audit

- [x] **`AuditLogger`** (FR-11, v1.0): one `tool_call` per call (success, error, blocked), plus `startup`, `shutdown`, `config_error`; the FR-11.2 schema, `dbPrincipal` and `endClient` (from `_meta`) included; `SqlText` `full` / `hash-only`; JSONL in `Audit.Directory` or the app-data default; rolling by day and size; retention by file count; a bounded channel (10,000) with one writer that flushes after every event; fail-open with a drop counter and a stderr warning; flushed on graceful stop.
- Tests: FR-11 v1.0 AC; no masked value and no password in audit or stderr; audit ≤ 2 ms p95 (recorded); an event is on disk without a stop and outlives a kill. (Until 2026-12-23 the test killed the process right after the answer, which FR-11.3 lets cost the event being written; on CI it sometimes did.)

Built (2026-12-23).
- **Cost**, p95 of 1,000: a call waits 0.001 ms for the queue; the write takes 0.016 ms on the writer's thread. The limit is 2 ms.
- One file per process: each holds its file open, and a second MeowQuery takes the next number. Half a line left by a killed process gets its line end before the next event.
- The tests' server processes write to a temporary directory of their own, never to the user's audit log.
- **Tests, M3.1 and M3.2 together:** 1,074, all passing on Windows (Core 786, integration 255, protocol 33). Core and protocol also pass in a Linux container, where files are locked and protected differently.
- **Manual, on `kiri`** with the read-only login, the preset on and one exclusion: names, e-mail, phone, birth date and national id masked, also through an alias in a join; the excluded column shown; a `DELETE` recorded as `blocked:READONLY_VIOLATION`; one event per call; no password in the audit log or on stderr. The preset doesn't know `kiri`'s `address` and `credit_card_last4`: they need rules (A-9).

### M3.3: Docs, packaging, exit check, release

- [x] **README** (§8 Docs, 2026-12-23): quick start; config reference; Claude Code setup, directly and through MeowHub; security notes (read-only is a guardrail, masking limits, the §5.3 gate and D-24, NTLM caveats); **"Use with MeowHub"**: MH-1, MH-1a (only long, random passwords in `secretEnv`), MH-3 with MeowHub's change classes, MH-6 (60 s tool timeout).
- [x] **MeowHub exit check** (FR-12 AC, manual): a MeowHub Debug build on a scratch data folder; every FR-12 AC item checked and recorded here, with the MeowHub commit used. Re-check FR-12.1 against that commit first (A-10).
  - Passed, by the owner (2026-12-23), on the owner's own MeowHub, installed v0.3.0 (`72a99a7`), instead of a Debug build. FR-12.1 was re-checked against that commit right after.
  - Seen in the audit file and MeowHub's server log: the 3 tools used from Claude Code; started with the database stopped, 3 tools listed, then `SOURCE_UNAVAILABLE` after 15.5 s; stopped after 10 idle minutes with "Stopped."; "no change" at the next start; the DSN with `***`.
  - Not seen in those logs: a call that times out. MeowHub's 30 s is covered by the host test (M1.5), which passed again the same day. MeowQuery's own limit was tried with the installed tool on `kiri`, without MeowHub: a heavy `SELECT` gave `TIMEOUT` after 41 s and was gone from the server. (`WAITFOR` can't be used for this: a read-only tool refuses it.)
  - Start-up on this laptop (i7-11390H), installed tool, 12 runs: median 893 ms, 653 to 1,256 ms. MeowHub's log shows about 2 to 3 s from "Starting" to "Started" (cold, with its own handshake).
  - The `kiri` database was made again on this machine by a new seed script (241,222 rows, 11 tables), kept outside the repo with its config. All 1,071 tests passed here too; the 3 explicit latency tests were not run.
- [x] **§11.2 release acceptance**, each item recorded with how it was checked (2026-12-23):
  - **AC, locally and on Linux CI:** 1,071 tests pass on Windows, and the CI run of `eb9c2d9` is green. One exception: masking latency on SQL Server (D-26).
  - **Corpus:** part of those tests, 213 refused statements for SQL Server and 225 for PostgreSQL, run against real servers. No write got through.
  - **Tokens:** the gate of 400 is a protocol test.
  - **Claude Code directly:** by the owner, with a config of its own and no MeowHub, on `kiri`. All 3 tools used; names and e-mails masked; a missing index found from the plan; `DELETE` and `WAITFOR` refused with `READONLY_VIOLATION`. The audit file has every call, from client `claude-code`.
  - **MeowHub:** the exit check above.
  - **Docs:** README, the box at the top and "Security".
- [x] **Release** (2026-12-23): tag `v1.0.0` on `b0bb253`, CI green, GitHub release with the tool package.

### M4: `integrated` and `ntlm` (gated)

Starts when Q1 is answered: the company SQL Server is reachable with an AD account, and a target database is confirmed to hold no real PII (D-22, D-24).

- [x] **NTLM spike S5** (`docs/spikes/ntlm.md`; done 2026-12-23, go): `LogonUser(LOGON32_LOGON_NEW_CREDENTIALS, LOGON32_PROVIDER_WINNT50)` with `DOMAIN\user`, then `WindowsIdentity.RunImpersonated` around `SqlConnection.OpenAsync` with `Integrated Security=true`. Check: `SELECT SUSER_SNAME()` returns `DOMAIN\user`; two sources with different accounts in one process each see their own; the pool doesn't mix identities; the identity flows through `async`; what a wrong password gives and how long it takes. Decide pooling on or `Pooling=false` (R-4), and go / no-go (§13.5).
- [x] `integrated` (FR-1.5) and `ntlm` (FR-1.6): one `LogonUser` token per source, kept until the process ends; warning for `ntlm` with `encrypt=false`; `dbPrincipal` in the audit.
  - Built 2026-12-23. 1,074 tests pass on Windows, 3 of them new. `integrated` was tried on a LocalDB instance made for it, with `--validate`. The spike logged in to a company server through NTLM (S5, part 2). MeowQuery itself connected to the same server with `--validate`. The owner confirmed that its database holds no real PII, and used the 3 tools on it from Claude Code directly: the right login and database, tables listed, rows read, an estimated plan, `DELETE` refused with `READONLY_VIOLATION`. The audit file has every call, as `ntlm:`.
  - Not tried: a wrong password on the real domain (it counts towards the lockout; done against the made-up server), and `integrated` on a machine in the domain.
  - [x] The same through MeowHub, with 1.0.1 (2026-12-23). The 3 tools were used from Claude Code: rows, a table's summary, an estimated plan. The audit file has the `execute_sql` as `ntlm:`, from client `MeowHub` for `claude-code`. The rest of the FR-12 AC doesn't depend on how the source logs in and was checked in M3.3; a refused `DELETE` was not tried again on this path.
  - **Found:** `dotnet tool install` without `-g` installs into the repository's tool manifest, and MeowHub goes on using the old global one.
- [x] Company sources set `ReadOnly: true` (R-13).
- Tests: FR-1 AC for `integrated` and `ntlm`, by hand on the owner's laptop, recorded here. The token handling is tested against a made-up server that notes which account logs in (`FakeNtlmServer`, Windows only), with the real Win32 calls.

### M5: SQLite and `--demo` (optional)

- [x] **Spike S6** (`docs/spikes/s6-sqlite.md`): how SQLite cuts SQL, what gets past `Mode=ReadOnly`, cancelling, locks, column origins.
- [x] SQLite lexer rules; `Microsoft.Data.Sqlite` connector; `Mode=ReadOnly` + `PRAGMA query_only = ON` for read-only tools; writes serialized (§8); the file created on first use, or checked at startup when every tool is read-only (FR-1.4); `search_objects` through `sqlite_schema` and pragmas; `EXPLAIN QUERY PLAN` and the timed `analyze`; ≥ 200 corpus cases.
- [x] `--demo` (FR-8): a bundled SQLite DB (about 10 tables, fake PII), built by a script in `demo/`, with the `pii` preset on, read-only.

Built (2026-12-23). 1,427 tests on Windows (Core 1,084, integration 302, protocol 41). In the last full run the start-up test failed at 1,094 ms on a busy machine, and passed when run again (see below).
- **Corpus:** 252 refused cases and 42 allowed ones; the file is the same byte for byte afterwards. Layer 2 alone (classifier left out) also leaves it unchanged, and no other file appears.
- **Found by running the corpus without the classifier:** `PRAGMA hard_heap_limit = 1` breaks the whole process. Refused on every tool.
- **Found in the spike:** the driver never returns from SQL with a NUL, and `VACUUM INTO` writes a file on a read-only connection.
- **Masking latency** (the test of M3.1): median 15.81 → 16.54 ms (+4.6%), within the 10%.
- **Demo:** 10 tables and a view, made in memory by `demo/demo.sql` instead of a database file in the repository. Tried with the tool installed from a local feed into a folder of its own.
- **The package grew from 5 to 22 MB**: SQLite's native library for every platform.
- **Start-up**, 11 runs each in turn on a busy machine: 1.0.1 min 572, median 843 ms; with SQLite min 592, median 898 ms.
- **Release** (2026-12-23): tag `v1.0.2` on `5c1f2cb`, CI green, GitHub release with the tool package. It includes 1.0.1, which had none.
- **Tried after the release** (2026-12-23, the installed 1.0.2 as a host runs it):
  - **WAL mode:** reads go on during another program's write and see what is only in the WAL; 20 writes at once; recovers after a kill. The database file stays the same byte for byte on a read-only tool, but an empty `-wal` and a `-shm` can stay next to it.
  - **2 GB, 8 million rows:** a lookup by key or index about 0.1 s or less, a full scan about 10 s, at most 63 MB of memory; time limit, stop and masking as they should be. `analyze` of an `UPDATE` of 1 million rows passed 50 s and took 5 s more to undo. With 100,000 rows: about 4.3 s, against about 3 s in plain SQLite from Python (another build of SQLite).
  - **UNC path to a share of the same machine:** fine in the default mode. In WAL mode a reader over the path missed a row written through the local path, with no error: not supported (README).
  - **Found:** after a large write is cut off (kill or stop), the journal stays and every read-only tool failed with "attempt to write a readonly database". It now says what to do (FR-1.4), and so does a WAL database whose extra files can't be made. With tests, and the corpus now runs in WAL mode too. Released in 1.0.3.
- **Not tested:** a share on another machine. (SQLite behind MeowHub: see 1.0.3.)

### 1.0.3

The SQLite messages above, the license texts of the libraries in the package, and the docs and package metadata brought up to date. No other change to the program.

- [x] **Review before the release** (2026-12-23), on `73ae310`, Windows:
  - All 1,428 tests pass (Core 1,084, integration 303, protocol 41); the 4 explicit latency tests were not run. No package with a known vulnerability.
  - **Core line coverage** from its unit tests alone: 89.4% (§8 asks for 80%).
  - **Formatter overhead** (§8, at most 10 ms p95), 1,000 rows × 20 columns from memory, 500 runs: median 2.8 ms, p95 6.4 ms with the default size cap.
  - **The three source forms** (DSN, `ConnectionString`, fields) each connect on SQL Server 2022, PostgreSQL 17 and SQLite, with `--validate`.
  - **Input closed during an endless SQLite query:** code 0 within the second, and the call is in the audit log.
  - 1.0.2, updated from 0.1.0 with `dotnet tool update`, works through MeowHub on `kiri`.
- [x] **Licenses:** `THIRD-PARTY-NOTICES.txt` with the texts from each project's own repository, and .NET's notices from its package, are in the tool package.
- [x] **SQLite as MeowHub hosts it:** the host test (M1.5) now runs on SQLite too. The host gives up after 30 s, the write is stopped and its lock is gone; definitions stay the same; the process ends by itself.
- [x] **`integrated`** (FR-1.5):
  - LocalDB (SQL Server 2025) on this machine, all 3 tools, `DELETE` refused.
  - **A test domain in containers** (Samba AD, SQL Server 2022, a Linux client): without a ticket the call gives `SOURCE_UNAVAILABLE`; after `kinit` all 3 tools work, `auth_scheme` is `KERBEROS` and `SUSER_SNAME()` the domain user. The containers are gone.
  - **Found:** on Linux the audit's `dbPrincipal` is the system's user, as FR-11.2 says, not the user of the ticket. In the README.
  - Not tried: a Windows machine in a domain.
- [x] **SQLite and LocalDB through MeowHub itself**, by the owner, with the released 1.0.3 (2026-12-23): Claude Code listed the tables and counted the orders on both, and the numbers were right. The audit file has the calls, from client `MeowHub` for `claude-code`, the LocalDB ones as `integrated:`. `explain_sql` was not used on this path. The configs are in `%USERPROFILE%\.meowquery\sqlite` and `localdb`.
- [x] **Release** (2026-12-23): tag `v1.0.3` on `398d296`, CI green, GitHub release with the tool package.

## v1.1: strict masking, `GO`, Entra ID

The owner's choice of what v1.1 is (PRD v1.1.1, D-27). Custom tools, database classification and the audit extensions are for later. Built 2026-12-23, version 1.1.0, **released 2026-12-24**.

- [x] **Strict masking** (FR-10.5), the new default. `SqlReader` reads a statement from the tokens of the existing lexer, `MaskedDatabase` knows what is masked in this database (views, computed columns, synonyms, partitions, functions), `StrictMasking` ties both to a call.
  - **No parser (A-7), decided on paper and not measured:** ScriptDom knows only T-SQL, so two of three engines would need a reader of our own anyway. What the reader doesn't know is refused, and only where masked data is named, so gaps cost a refusal and not a leak.
  - **Corpus:** 131 refused cases on PostgreSQL, 114 on SQLite, 120 on SQL Server, and 46 to 50 per engine that must run. Every line first runs on the engine without masking. Plus SQL put together at random, and very deep SQL.
  - **Leaks found by the tests while building, all closed:** `EXEC sp_rename` took a mask away; SQLite's full-text tables have a hidden column with all the text; SQLite takes a select's alias in `ON`; a `SELECT` inside brackets that were skipped (`TABLESAMPLE ((SELECT …))`); text after a statement that had ended.
  - **Latency** (200 runs in a random order, memory collected before each; medians, off → best-effort → strict): 1,000 rows × 20 columns: SQLite 6.94 → 7.60 → 7.97 ms, PostgreSQL 17 5.56 → 5.86 → 6.63 ms, SQL Server 7.16 → 8.73 → 11.03 ms. One row: 0.58 → 0.65 → 1.14, 1.60 → 1.62 → 2.53, 1.10 → 2.12 → 4.41 ms. So a fixed time per call, and **over the 10%** of the FR-10 AC: **accepted by the owner (D-28).** The test measured in a fixed order before, where the garbage collections kept hitting the same mode; M3.1's numbers came from that.
  - **Latency measured again** before that decision (2026-12-23, AMD Ryzen 9 PRO 8945HS, idle; the same test 3 times, one engine at a time). Strict against off, medians, lowest to highest of the 3 rounds; the third round was slower nearly everywhere:

    | Engine | 1,000 rows × 20 columns: off | best-effort | strict | One row: off | strict |
    |---|---|---|---|---|---|
    | SQLite | 5.43–6.15 ms | +5 to 8% | +13 to 15% | 0.34–0.38 ms | 0.71–0.81 ms |
    | PostgreSQL 13 | 4.87–5.88 ms | +1 to 3% | +16 to 20% | 1.36–1.53 ms | 2.09–2.39 ms |
    | PostgreSQL 17 | 4.71–5.58 ms | +5 to 7% | +18 to 23% | 1.40–1.65 ms | 2.16–2.54 ms |
    | SQL Server 2022 | 6.50–8.75 ms | +18 to 21% | +48 to 56% | 0.76–1.24 ms | 3.39–4.41 ms |

- [x] **`GO`** (FR-2.3): a batch ends at a line with only `GO`. `GO n` and `GO;` are refused before anything runs.
- [x] **Entra ID** (FR-1.8): `entra-default`, `entra-managed-identity`, `entra-service-principal`, through `Microsoft.Data.SqlClient.Extensions.Azure` 1.0.0. Not 7.0.2 or later of the driver with it, which bring a native login broker.
  - Tested with a made-up token service and a made-up server that notes the token (`FakeEntraServer`).
- **Tests** on Windows: Core 1,628, integration 343 (4 more only by hand), protocol 42. No package with a known vulnerability, all licenses allowed.
- **Package:** 22.5 → 23.5 MB. **Start-up**, 11 runs each, installed tools: 1.0.3 median 320 ms, now 325 ms.
- **Not tested:** a real Entra tenant or Azure SQL, `entra-service-principal` beyond its connection string, and SQL Server older than 2022 with strict masking.
- [x] **Strict masking through MeowHub** (v0.4.0, 2026-12-23), with 1.1.0 packed from the `v1.1` branch and installed over 1.0.3, from Claude Code. The configs were left as they were: on SQLite and LocalDB, with masking on and no `Mode`, `UPPER(email)` showed the address with 1.0.3 and gives `MASKING_VIOLATION` now, as do `WHERE email …`, `DISTINCT email` and a plan of such a query. Renamed columns, subqueries, a CTE and a join come masked. `GO` splits, `GO 5` and `DELETE` are refused. On `kiri`, with masking off, nothing changed. The audit files have the calls, from client `MeowHub` for `claude-code`.
- [x] **Docs:** the README is an overview with a quick start; the details moved to guides in `docs/`.
- [x] **Release** (2026-12-24): tag `v1.1.0` on `dfd0818`, CI green, GitHub release with the tool package.
- **To know when updating:** a config with masking on becomes strict. `"Mode": "best-effort"` brings the old behaviour back.

## v1.1.1: security hardening

A code review and security audit of v1.1.0 (`5be7a36`, 2026-12-25) found that strict masking (FR-10.5) could be bypassed on all three engines, including through a read-only tool — against this plan's claim that a gap costs a refusal and not a leak. No write was possible through a read-only tool, no secret is in the repo or its history, and no package has a known advisory. Findings, payloads and per-item status are in `backlog.md`, kept untracked while the payloads still work against the public 1.1.0. Confirmed on real engines on `kiri` (SQL Server 2022, PostgreSQL 13 and 17, SQLite). Built and committed 2026-12-26 as five commits on `v1.1.1`.

- [x] **Group A — leaks through a read-only tool:** A1 PostgreSQL `OPERATOR(...)` operand taken for an alias; A2 collation ligatures (ß/æ/œ/þ) folded; A3 `ORDER BY`/`GROUP BY`/`DISTINCT ON` positions (ROLLUP, GROUPING SETS, leading `+`), while a number inside a function call is not one; A4 SQLite `x IN t` over a masked table or CTE; A5 an FTS5 external-content table takes its content's mask; A6 a duplicate column the engine renames after USING is masked; A7 a value is redacted even where it stands in the call's own SQL, so an error can't be an oracle; A8 more blocked introspection functions, functional notation of a masked routine, DBCC.
- [x] **Group B — leaks through a writable tool:** B1 a plan result set taken only when every row is a ShowPlan XML document; B2 a CTE no longer shadows the real UPDATE/DELETE target (except on SQL Server); B3 `standard_conforming_strings = off` refused, in a string too; B4 `EXEC @rc = @p`; B5 a statement following CREATE/ALTER TABLE/USE with no `;`; B6 `SET STATISTICS`/SHOWPLAN/FMTONLY/NOEXEC; B8 a CREATE/ALTER of a routine whose body reads masked data refused, a PostgreSQL dollar-quoted body too, `pg_namespace` in the stamp.
- [x] **Group C — wrong results or DoS:** C1/C5 the SQLite catalog and search read per table; C2 the catalog re-read only when the schema stamp moves; C3 a message when a read stops at the row limit with more result sets; C4 `ColumnMask.SameAs`; C6 no catalog re-read after BEGIN/SET; C7 a process pragma refused as a string; C8 the SQLite LIKE pattern length capped and the lexer made linear on a `:` run.
- [x] **Group D — lower severity:** D1 remote PostgreSQL requires TLS with no `SslMode` set; D2 CI actions pinned by SHA; D4 a preset ending matches a whole field; D5 a schema of this database is not "another database"; D7 an `INSERT … OUTPUT` records what it changed for the audit; D8 the audit file handle is closed on a throw during setup; D9 a `;` inside brackets doesn't split a statement; D12 `SET LOCK_TIMEOUT` on the SQL Server metadata read with a fall back to the cached catalog, so another session's uncommitted DDL can't block every strict call.
- **Deferred, re-verified as not leaks** (2026-12-26): D3 (lock files break restore in this `.slnx`/CPM/SDK combo — SDK work); D6 (`COUNT(email) AS email` over-masks a harmless aggregate; a tri-state sentinel is risky); D10 (split `SqlReader.cs`, a refactor, no behaviour change); D11 (a view stays masked until the next DDL after a `GRANT VIEW DEFINITION` — the safe direction).
- **Commits on `v1.1.1`:** `9ba9e19` A, `955366b` B, `e247d08` C, `a12e8b0` D, `6e4edaa` D12. The groups were interwoven in the code, so the split needed line-level staging; checked by `git diff` against the pre-split tree being empty.
- **Tests:** Core 1,673, integration green on SQL Server 2022 + PostgreSQL 13/17 + SQLite, protocol 42. New theories encode every audit bypass and the legitimate SQL near it; a SQL Server integration test holds uncommitted DDL on a second connection for D12.
- [x] **No release of its own:** merged to `main` and tagged `v1.1.1` (2026-12-26), then released as part of 1.2.0 (2026-12-29). `backlog.md` stays untracked.
- **To know when updating:** remote PostgreSQL with no `SslMode` now requires TLS; set it to `disable` or `prefer` if the server can't do TLS.

## 1.2.0: what the agent and the audit log see

From a look at another MCP server (PeterGuard), whose ideas were compared with MeowQuery's. Built 2026-12-29 (D-29).

- [x] Preset `pii-vi` (FR-10.2). **Found by its test:** PostgreSQL makes one word of an unquoted `SoDienThoai`, so longer terms also count as the beginning of such a name.
- [x] `masked` in a result, and "Personal data is masked." in the description of `execute_sql` (FR-9.1, FR-2.6).
- [x] `redact-literals`, the new default (FR-11.2).
- [x] `--validate` warns about a login that may write behind read-only tools (FR-5.4, R-1). **Found by its test:** every member of `db_datareader` owns the empty schema of that name; those schemas are left out.
- **Left out:** hiding expressions and the values in error texts. They were first built on 1.0.2, on a checkout that was 16 commits behind; strict masking does both better.
- **Known limit:** in best-effort mode a preset goes by the table's column on SQLite, not by the name that a view gives it. Strict mode masks both.
- **Tests** on Windows: Core 1,688, integration 353 (8 more only by hand), protocol 42. In the full run the SQL Server host test and the start-up test timed out while the machine was short of memory, and passed when run on their own. No package with a known vulnerability, all licenses allowed.
- **Start-up**, 15 runs each in turn on the same busy machine: 1.1.1 median 1,079 ms, now 971 ms.
- **Not tested:** 1.2.0 through MeowHub.
- [x] **Release** (2026-12-29): tag `v1.2.0` on `914b8a7`, CI green, GitHub release with the tool package.

## 1.2.1: which session made a call

Asked for by the owner, for MeowHub's Audit log. Built 2027-01-01.

- [x] `callId` in the `tool_call` event, from `_meta["claudecode/toolUseId"]` (FR-11.2, FR-12.1). **Found by its test:** a `_meta` with the same key twice cost the call its answer and its event, although the SQL had run. Reading `endClient` already had this fault; fixed.
- **Known limit:** half a surrogate pair anywhere in `_meta` makes the MCP SDK refuse the request before MeowQuery sees it, so the SQL doesn't run and there is no event.
- **Review:** a code review and a security review of the change found nothing to fix.
- **Tests** on Windows, Release build: Core 1,701, integration 353 (8 more only by hand), protocol 49. No package with a known vulnerability, all licenses allowed. The package was installed into a folder of its own and called with `--demo`.
- **Through MeowHub**, by its own session: the change was tried on 1.1.1 (before the rebase) behind a Debug build of MeowHub `2d9ebc8`, with Claude Code on SQLite. All 3 calls had the right `callId`. **Not tested:** 1.2.1 itself through MeowHub.
- [ ] **Release:** push `main`, CI green, tag `v1.2.1`, GitHub release with the tool package.

## Requirement map

| PRD | Slice |
|---|---|
| FR-1 Connections | M1.1 (config, DSN), M1.3 (SQL Server `sql`), M1.4 (PostgreSQL), M4 (`integrated`, `ntlm`), M5 (SQLite), v1.1 (Entra ID) |
| FR-2 Built-in tools | M1.1 (registry, naming, stable definitions), M1.3–M1.4 (`execute_sql`, `search_objects`), M2 (`explain_sql`) |
| FR-4 Guardrails | M1.2 (layer 1, caps), M1.3–M1.4 (layer 2, row limit, timeouts per engine) |
| FR-5 Configuration | M1.1 |
| FR-6 Transport | M1.0 (S1), M1.1 |
| FR-7 CLI | M1.1 (`--validate` grows per connector) |
| FR-8 Demo | M5 |
| FR-9 Responses, errors, logging | M1.1 (envelope, logging), M1.2 (codes, formatter) |
| FR-10 Masking | M3.1 (best-effort), v1.1 (strict) |
| FR-11 Audit (v1.0) | M3.2 (the graceful-stop flush is wired in M1.1) |
| FR-12 MeowHub | M1.1 (MH-2, MH-4, MH-5, MH-9, MH-10, MH-12), M1.2 (MH-7, MH-8, MH-11), M1.5 (host test, first use), M3.3 (MH-1, MH-1a, MH-3, MH-6 docs; exit check) |
| §8 Non-functional | M1.1 (startup, token gate, CI), M1.2 (streaming), M3.1–M3.2 (benchmarks), M3.3 (packaging) |
| §11.2 Release acceptance | M3.3 |
