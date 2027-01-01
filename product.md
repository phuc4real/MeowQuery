# MeowQuery — Product Requirements Document

| Field | Value |
|---|---|
| Product | MeowQuery |
| Type | Local Model Context Protocol (MCP) server for relational databases, used by AI coding agents |
| Stack | C# / .NET 10 (LTS) |
| Databases | SQL Server, PostgreSQL, SQLite |
| Transport | stdio (local only) |
| License | MIT |
| Status | **v1.2 released** (1.2.0), 1.2.1 ready |
| Date | 2026-12-21, last changed 2027-01-01 |

**Revision history**
| Version | Change |
|---|---|
| v0.1 | Initial draft from research on `bytebase/dbhub` and `googleapis/mcp-toolbox` |
| v0.2 | Decisions: name, .NET 10, MIT, `explain_sql` on by default, `MaxRows` = 400, `QueryTimeout` = 40 s, `GO` in v1.1, masking scoped to PII |
| v0.3 | Decisions: actual plans (`analyze`), Entra ID in v1.1, PII from DB classification metadata, no SQLite audit sink, pilot = developers |
| v0.4 | Decision: SQL Server NTLM with explicit domain credentials |
| **v1.0** | **Final.** Scope cut to fit 1 dev / 1–2 months. Release split into v1.0 Pilot and v1.1 Governance. HTTP + auth removed (local stdio only). NTLM is Windows-only |
| v1.0.1 | **MeowHub compatibility** (D-20, FR-12). Startup no longer connects to databases. Response cap lowered to 80,000 characters, with row-aware truncation. MCP result shape defined. Graceful stop on stdin EOF. Stable tool definitions and the `ToolNameSuffix` option |
| v1.0.2 | **MeowHub re-check** against MeowHub `9fa3740` (M4b closed, M5 in progress). Gateway behaviour unchanged. Corrected MeowHub's change classes (FR-12.1). Source `Id` character rule. `secretEnv` only for passwords (MeowHub masks vault values inside results). Server-count limit vs one server per database. Relative paths resolve against the config folder. O-5, O-6 updated; O-7 (M8 `_fields` projection) added |
| v1.0.3 | **Rescoped for one user** (D-21 to D-24). The owner is the only user, part-time. v1.0 is delivered in milestones M1–M3, with M4 (company SQL Server through `integrated`/`ntlm`) gated on network access and a PII check. SQLite, `--demo`, the team pilot and public distribution move to M5 / later. Test databases run in Docker (Kiri). Plan points P1–P6 settled: `Id` rule in FR-1.1, SQLite file creation, FR-2.6 placement, source `Description` cap, large plans, `dbPrincipal` |
| v1.0.4 | Spike S2 findings in FR-4.1 (SQL Server layer 2): `COMMIT`/`ROLLBACK` inside the user's SQL escape the rolled-back transaction, some `DBCC` and `CHECKPOINT` act outside it, `ApplicationIntent=ReadOnly` does nothing without an AG. Adds the `@@TRANCOUNT` escape check |
| v1.0.5 | **FR-4.1 escape check fixed:** the transaction id is compared before and after the batch, because `@@TRANCOUNT` alone misses `COMMIT; …; BEGIN TRAN` and flags ordinary errors that roll back (spike S2, second part). **MeowHub re-check** against `fac3957`: a timed-out call is cancelled at the server (O-5 answered on MeowHub's side), the end client's name arrives in `_meta` (O-6 closed, `endClient` in FR-11.2), only likely secrets are ticked Secret on import (R-11 lower). The first real database is a SQL Server one (D-25) |
| v1.0.6 | Config details settled while building M1.1: `${VAR}` in a DSN's user or password is taken as it is (FR-5.3); an unknown setting is an error (FR-5.4); a flag wins over the other flag's variable (FR-5.1); a config error exits with code 2 (FR-1.4) |
| v1.0.7 | Read-only classifier settled while building M1.2, checked against real servers (FR-4.1): SQL Server's help procedures by exact name instead of `sp_help*`, which let a user's own `sp_help_mine` write; refused words count anywhere in T-SQL, which needs no `;`; a list of refused PostgreSQL functions. Statement splitting and result details (FR-2.3, FR-4.4). Until masking is built, `Masking.Enabled: true` refuses to start (FR-10.4) |
| v1.0.8 | Settled while building M1.3 (SQL Server): the escape check runs after each statement (FR-4.1); a statement that writes, or that runs in an open transaction, is not cancelled at the row limit (FR-4.2); row counts from `sys.partitions`, which a read-only login can read, and the exact `search_objects` shapes (FR-2.4); one time limit for the whole call (FR-4.3); an open transaction is rolled back at the end of a call (FR-2.3); `--validate` exits with 1 when a source can't be reached (FR-7) |
| v1.0.9 | Settled while building M1.4 (PostgreSQL): on a read-only tool each statement has its own `READ ONLY` transaction (FR-4.1); a `SELECT` that writes through a function is not cancelled at the row limit (FR-4.2); the server-side time limit is set for the session (FR-4.3); values come as the server writes them (FR-4.4); `sslrootcert` is always checked, GSS encryption is off (FR-1.2); extensions' objects are left out of `search_objects` (FR-2.4); no `COPY` to or from the client (FR-2.3) |
| v1.0.10 | Settled while building M3.1 and M3.2. **Masking (FR-10.4):** how each driver tells a column's origin (spike S4), what matches by name only, `Masking.Enabled` no longer refused, the notice in ASCII (stderr has the console's code page on Windows). The 10% limit is missed on SQL Server on a fast local database. **Audit (FR-11):** a file per process, `eventId` is a UUIDv7, when a `config_error` can be recorded. `@@ROWCOUNT` (FR-2.3) |
| v1.0.11 | **D-26:** SQL Server is excepted from the 10% masking latency limit (FR-10 AC). **MeowHub re-check** against `72a99a7` (v0.3.0): what MeowQuery relies on is unchanged; secrets are found in more escaped forms, a slow answer begins after 5 s, Omni and `_fields` moved from M8 to M12, and `_fields` can be turned off per server (O-7 answered). O-5 closed. The package is portable, not ReadyToRun (§5.1, §8), as built since M1.5 |
| v1.0.12 | Settled while building M4 (FR-1.6, spike S5): SqlClient's pool can't tell two `ntlm` sources apart by itself, so each has its own connection string; no reconnect inside a command; after a login the domain refused, no new try for 5 minutes, against account lockout |
| v1.0.13 | Settled while building M5 (SQLite, `--demo`; spike S6): no attached databases on a read-only tool, since `VACUUM INTO` writes a file even there; pragmas that change the whole process are refused on every tool; SQL with a NUL is refused (FR-4.1); locks and the time limit (FR-4.3); how columns are followed, views included (FR-10.4); a missing file (FR-1.4); the demo database is built in memory from `demo/demo.sql` (FR-8) |
| v1.0.14 | SQLite files tried in WAL mode, at 2 GB, over a network path and after a write that was cut off (FR-1.4): what a read-only tool says when a journal or a WAL file stops it; WAL over a network path is not supported |
| v1.0.15 | Brought in line with what is built, before 1.0.3: the v1.0 AC are ticked, except `integrated` on a Windows machine in a domain, which was not tried; the package carries the license texts of its libraries (§8); solution layout (§9.1), test tools (§10), roadmap (§12); secrets come from the environment only (§8) |
| v1.1.0 | **v1.1 rescoped (D-27) and built:** strict masking, `GO`, Entra ID. Custom tools, database classification and the audit extensions move to later (§5.4). **Strict masking (FR-10.5)** as built: it is the default, it follows columns through subqueries, CTEs and views, and refuses what it can't follow; `DISTINCT`, `UNION` without `ALL`, copies to unmasked places, other databases and names that show data or SQL of others are refused too; error messages lose their values. A-7 settled: the custom lexer with a reader of our own, no ScriptDom. The 10% latency limit is not met by strict mode (FR-10 AC). **Entra ID (FR-1.8):** three modes, none of them interactive. **`GO` (FR-2.3).** What real PII needs is new in §5.3 |
| v1.1.1 | **D-28:** strict masking is excepted from the 10% latency limit, on all three engines (FR-10 AC). Measured again first, with the same outcome |
| v1.1.2 | **Security audit of 1.1.0 and hardening (software release 1.1.1, 2026-12-26).** A review found strict masking (FR-10.5) could be bypassed on all three engines, including through a read-only tool; all of it is now refused, with the known-good SQL near each case still running. **Decision:** a remote PostgreSQL source with no `SslMode` set now requires TLS, where 1.1.0 would accept plaintext (FR-1.2). No requirement changed; the fixes bring the build in line with FR-10.5 as written. Findings are in `backlog.md` |
| v1.2.0 | **Software release 1.2.0 (D-29)**, after a look at another MCP server (PeterGuard): preset `pii-vi` for Vietnamese column names (FR-10.2); the agent is told what is masked, by `masked` in a result (FR-9.1) and a sentence in the description (FR-2.6); `redact-literals`, now the default (FR-11.2); `--validate` warns about a login that may write behind read-only tools (FR-5.4, R-1) |
| v1.2.1 | **Software release 1.2.1.** The audit log records the client's id of the call as `callId` (FR-11.2, FR-12.1), so that MeowHub can find the Claude Code session behind it |

> **How to read this document**
> - **[Fact]** marks what we observed in the reference projects' public README and docs. These claims were not verified against their source code.
> - **[Decision]** marks something confirmed by the stakeholder (IDs D-x, see §13.1).
> - **[Proposal]** marks a design choice made in this PRD.
> - **[Assumption]** marks an item that is unconfirmed (IDs A-x, see §13.2).
> - Each functional requirement is tagged with its release: **v1.0**, **v1.1** or **later**.

---

## 1. Overview

### 1.1 Problem
Developers using AI coding agents (Claude Code, Cursor, VS Code Copilot, etc.) want the agent to explore database schemas, run queries and help tune slow SQL. Existing open-source MCP database servers don't fit our .NET / SQL Server environment:

- **No Windows Integrated authentication for SQL Server.** DBHub uses the `tedious` driver, which has no SSPI or Kerberos support **[Fact]**. Our SQL Server estate relies on AD identities.
- **No PII masking or audit.** DBHub sends users to Bytebase's commercial product for data masking and audit logging **[Fact]**. MCP Toolbox documents neither, as far as the docs we read go.
- **Not extensible in C#.** DBHub is TypeScript and MCP Toolbox is Go. Our team wants to own and extend the server in C# **[Decision D-15]**.
- **Large tool catalogs cost context.** DBHub's own benchmark puts MCP Toolbox's prebuilt toolset at about 3,901 tokens of tool definitions, against 261 for DBHub's 2 tools **[Fact, vendor benchmark]**.

### 1.2 Vision
A **token-conscious, local MCP server for SQL Server, PostgreSQL and SQLite, built natively on .NET**. Its focus is schema exploration, querying and **query optimization**. It adds guardrails (read-only, row limits, timeouts), PII masking and audit logging.

### 1.3 Positioning
- **Model:** DBHub. Few tools, low token cost, progressive schema disclosure, per-tool guardrails.
- **Usage model:** local only. The coding agent spawns MeowQuery over stdio on the developer's machine **[Decision D-16]**.
- **Host:** MeowQuery must also work as a local server behind **MeowHub's MCP gateway** (connector `mcp-stdio`), which then exposes it to Claude Code **[Decision D-20]**. See FR-12.
- **Differentiators vs DBHub:**
  1. SQL Server Windows Integrated auth, plus NTLM from non-domain-joined Windows machines.
  2. `explain_sql` with actual execution plans.
  3. Built-in PII masking and audit logging.
  4. Native .NET, extensible in C#.

---

## 2. Goals and Non-goals

### 2.1 Goals
| # | Goal | Measured by | Release |
|---|---|---|---|
| G1 | Let a coding agent explore schemas and query SQL Server, PostgreSQL and SQLite | Built-in tools work on all 3 engines | v1.0 |
| G2 | Keep context cost minimal | Default tool definitions (3 tools) ≤ 400 tokens (cl100k_base) | v1.0 |
| G3 | Support query optimization work | Estimated and actual plans via `explain_sql` on all 3 engines | v1.0 |
| G4 | Prevent accidental writes where configured | Zero writes pass the read-only test corpus | v1.0 |
| G5 | Connect with AD identities on SQL Server | `integrated` and `ntlm` (Windows) work | v1.0 |
| G6 | Mask PII in tool output | v1.0: best-effort masking. v1.1: strict, bypass-resistant masking | v1.0 / v1.1 |
| G7 | Make every tool call traceable | 1 audit event per call | v1.0 |
| G8 | Trivial install and setup for .NET developers | One command (`dnx MeowQuery` or `dotnet tool install`) plus a DSN or a JSON file | v1.0 |

### 2.2 Non-goals
- **Remote or shared deployment.** There is no HTTP transport, network listener, or HTTP/token authentication. MeowQuery runs locally under the developer's identity **[Decision D-16]**.
- Approval workflows, schema migrations, RBAC or per-user permissions. The database stays the permission boundary.
- Engines other than SQL Server, PostgreSQL and SQLite.
- SQL templating by string interpolation (as in MCP Toolbox `templateParameters`).
- MCP Resources and Prompts. DBHub exposes neither **[Fact, per docs read]**.
- NTLM with explicit credentials on Linux, macOS or Docker **[Decision D-17]**.

---

## 3. Users and Use Cases

| Persona | Use case | Release |
|---|---|---|
| **The owner, as a developer** **[Decision D-12, D-21]** | Ask the coding agent about dev/local DB schema and data. Generate and debug queries. Tune slow queries with plans | v1.0 (M1–M3) |
| **The owner, using MeowHub** | Run MeowQuery as a local server in MeowHub's MCP gateway, with its secrets kept in MeowHub's vault, so that MeowHub is the only MCP entry in Claude Code | v1.0 (M1) |
| **The owner, on a non-domain-joined Windows laptop** | Connect to the company's SQL Server with an AD account via NTLM | v1.0 M4, gated (D-22) |
| **Other developers (team pilot)** | Same as the first row | Later, on demand (§13.5) |
| **Anyone working with real PII data** | Same as above, against a DB containing real personal data | **v1.1 only**, with what §5.3 asks for |

**Usage facts:**
- The only user of v1.0 is the owner, working part-time on MeowQuery (about 10–15 hours a week) next to MeowHub **[Decision D-21]**.
- MeowQuery v1.0 is used only against databases with **fake/seed data, no real PII** **[Decision D-18, D-24]**. Some of the company's databases do hold real PII; those stay out of reach until the owner decides otherwise under §5.3.
- Usage is local, with coding agents: Claude Code, directly or through MeowHub.

---

## 4. Competitive Analysis

### 4.1 Feature comparison

| Capability | DBHub **[Fact]** | MCP Toolbox **[Fact]** | MeowQuery **[Proposal/Decision]** |
|---|---|---|---|
| Runtime | Node.js ≥ 22.5 (TypeScript) | Go binary, plus SDKs | .NET 10 |
| Engines | PG, MySQL, MariaDB, SQL Server, Oracle, ClickHouse, SQLite | 30+ (incl. `postgres`, `mssql`, `sqlite`) | SQL Server, PostgreSQL, SQLite |
| Default tools | 2 (`execute_sql`, `search_objects`) | Many in prebuilt configs | 3 (`execute_sql`, `search_objects`, `explain_sql`) |
| Execution plans | `explain_sql` opt-in (details not read) | Not in docs read | Estimated + **actual** plans (v1.0) |
| Custom tools | TOML `[[tools]]`, typed params | YAML tools, typed params, `templateParameters` | JSON, typed params, binding only (later) |
| Config | TOML + CLI + env | YAML, `${ENV:default}` | JSON (.NET IConfiguration) + CLI + env |
| Read-only | Per tool: keyword classifier + engine read-only | Docs recommend a read-only DB identity | Per tool: tokenizer classifier + engine read-only |
| Row limit / timeouts | `max_rows` (+1 probe), `query_timeout`, `connection_timeout` | Not prominent in docs read | `MaxRows` 400, `QueryTimeout` 40 s, `ConnectionTimeout` |
| Transports | stdio, HTTP | stdio, HTTP | **stdio only** |
| SQL Server Integrated auth | No | Not documented | **Yes (v1.0)** |
| SQL Server NTLM (explicit domain creds) | Yes (`authentication=ntlm` + `domain`) | Not documented | **Yes, Windows only (v1.0)** |
| SQL Server Entra ID | Yes (access token, service principal) | Not documented | Yes: signed-in user, managed identity, service principal (v1.1) |
| PII masking | No (Bytebase commercial) | No (in docs read) | Best-effort (v1.0), strict (v1.1) |
| Audit logging | Workbench request traces; full audit is Bytebase commercial | OpenTelemetry traces and metrics | JSONL audit (v1.0) |
| SSH tunnel | Yes | No | Later |

### 4.2 Adopt, adapt or skip
| Decision | Item | Rationale |
|---|---|---|
| **Adopt** (DBHub) | Minimal tool surface, `search_objects` with `detail_level`, source-suffixed tool names, response envelope, +1 probe-row truncation, two-layer read-only, `${VAR}` fail-fast interpolation, `--demo` | Proven token efficiency and safety model |
| **Adopt** (Toolbox) | Typed parameter constraints (`allowedValues`, `minValue`, `maxValue`); bound values only | Safer custom tools (later) |
| **Adapt** | Config: TOML/YAML becomes JSON + IConfiguration | Native to .NET developers |
| **Skip** | HTTP transport and auth, Toolbox `templateParameters`, prebuilt catalogs, SDKs | Local use only; injection risk; token cost |
| **Add** | Actual plans, Integrated + NTLM auth, PII masking, audit | Differentiators (§1.3) |

---

## 5. Scope and Release Plan

### 5.1 v1.0 — Personal (the owner, part-time) **[Decision D-15, D-21]**

v1.0 is built in milestones, in order of value to its one user. v1.0 is released after M3. M4 waits for its gate. M5 is optional.

| Milestone | Area | In scope |
|---|---|---|
| **M1 — Usable through MeowHub** | Engines | SQL Server, PostgreSQL |
| | Transport | stdio |
| | Tools | `execute_sql`, `search_objects` |
| | Guardrails | Per-tool `ReadOnly` (two layers), `MaxRows` 400, `QueryTimeout` 40 s, `ConnectionTimeout`, response size cap |
| | SQL Server auth | `sql` |
| | PostgreSQL auth | Username/password, `sslmode` |
| | Config | JSON file, `--dsn` shortcut, CLI flags, env vars, `${VAR}` interpolation, startup validation, `--validate` |
| | MeowHub | FR-12 as far as code goes (MH-2, MH-4, MH-5, MH-7 to MH-12) |
| **M2 — Query tuning** | Tools | `explain_sql` (estimated + `analyze`) on SQL Server and PostgreSQL |
| **M3 — Safety, then v1.0 release** | Masking | **Best-effort**: `pii` preset + explicit rules + `Exclude`, applied to result columns |
| | Audit | **Minimal**: JSONL file with rotation and retention, fail-open |
| | Docs, MeowHub | README with "Use with MeowHub" (MH-1, MH-1a, MH-3, MH-6), MeowHub exit check (FR-12 AC) |
| | Distribution | .NET tool package installed from a local feed (`dotnet tool install -g --source`), portable |
| **M4 — Company SQL Server (gated, D-22)** | SQL Server auth | `integrated`, `ntlm` (Windows only) |
| **M5 — Optional** | Engines, extras | SQLite connector, `--demo` with a bundled SQLite sample DB |

**Gate for M4:** the laptop can reach the company's SQL Server with an AD account, **and** the target database is confirmed to hold no real PII (§5.3).

**Engines in the FRs:** requirements and AC that name SQLite, or say "all 3 engines", apply to SQL Server and PostgreSQL until M5 ships SQLite. `integrated` and `ntlm` requirements and AC apply from M4.

**Moved out of v1.0 (later, on demand, §13.5):** a team pilot, NuGet publishing, self-contained binaries (win-x64, linux-x64, osx-arm64), SBOM, MCP registry entry, smoke tests with Cursor and VS Code, a Windows CI job.

### 5.2 v1.1 — Governance
| Area | Items |
|---|---|
| Masking | **Strict mode** (blocks masked columns used in expressions or predicates), redaction of masked values in DB error messages |
| SQL Server | `GO` batch separator **[D-6]**, Entra ID authentication **[D-10]** |

Moved to later by D-27: custom tools (FR-3), PII from database classification metadata (FR-10.6), the audit extensions (FR-11.4). Of those, `redact-literals` came in 1.2.0 (D-29).

### 5.3 Release gate for real PII
MeowQuery **must not be pointed at a database with real PII with best-effort masking**, which expressions such as `UPPER(email)` get around, or without masking. Query results go into the coding agent's context. Strict masking (v1.1) is a guardrail, not access control, so a database with real PII also needs:
1. `Masking.Mode` `strict`, with a rule for every PII column. The preset only knows common column names; a name in a column called `notes`, or in free text, is not masked.
2. A login that can't read more than it must: column permissions, or views without the PII. This is what holds when the guardrail doesn't.
3. The owner's decision for that database. Some of the company's databases hold real PII **[Fact, owner]**, and D-24 stands: a company database is added only after the owner confirms that it holds none. When in doubt, it holds some.

The README and the masking docs say so, and so does a startup notice whenever masking is enabled.

### 5.4 Later (unscheduled, on demand)
Custom tools (FR-3), PII from database classification metadata (FR-10.6), audit extensions (FR-11.4), `health_check` tool, SSH tunnel, config hot reload, OpenTelemetry, Docker image, NTLM on Linux/macOS/Docker, HTTP transport with authentication, additional engines. Each one needs a concrete use case before it is scheduled.

---

## 6. Functional Requirements

Each FR has a release tag and **Acceptance Criteria (AC)**.

### FR-1 Connections and Sources — v1.0 (Entra ID: v1.1)

**FR-1.1 Source definition.** Each source has a unique `Id` (the rule is in FR-2.2), plus one of:
- a `Dsn`;
- a raw `ConnectionString` together with `Type`;
- discrete fields: `Type`, `Host`, `Port`, `Database`, `User`, `Password`, and engine-specific fields.

**FR-1.2 DSN formats:**

| Engine | DSN | Notes |
|---|---|---|
| SQL Server | `sqlserver://user:pass@host:1433/db?encrypt=true&trustServerCertificate=false&instanceName=SQLEXPRESS&applicationIntent=ReadOnly` | `authentication=`: `sql` (default), `integrated`, `ntlm` (FR-1.6), `entra-default`, `entra-managed-identity`, `entra-service-principal` (FR-1.8) |
| PostgreSQL | `postgres://user:pass@host:5432/db?sslmode=verify-full&sslrootcert=/path/ca.pem&search_path=app` | `postgresql://` also accepted. `sslmode`: `disable`, `require`, `verify-ca`, `verify-full` |
| SQLite | `sqlite:///C:/data/app.db`, `sqlite:///./rel.db`, `sqlite:///:memory:` | Relative paths resolve against the config file directory, or the CWD when there is no config file. Under MeowHub the CWD defaults to `%USERPROFILE%` (FR-12.1), so use an absolute path with `--dsn` |

PostgreSQL details:
- `sslrootcert` with `sslmode=require`, or with no `sslmode`, checks the certificate as `verify-ca` does. This is how `libpq` treats `require`; Npgsql alone would ignore the file.
- Without `sslmode` and `sslrootcert`, TLS is used when the server offers it, unchecked.
- GSS encryption is off, because Npgsql would try it before TLS and skip the certificate check. A raw `ConnectionString` can turn it on.

**FR-1.3 Drivers:**
- SQL Server: `Microsoft.Data.SqlClient`.
- PostgreSQL: `Npgsql`.
- SQLite: `Microsoft.Data.Sqlite`.

ADO.NET pooling is used, with `MaxPoolSize` configurable per source (default 10).

**FR-1.4 Startup behaviour.**
- **Config errors fail startup:** schema, references, missing `${VAR}`, `ntlm` on non-Windows. MeowQuery exits with code 2 and the reason on stderr.
- **Startup never connects to a database** (FR-12, MH-2). Sources connect on first use, and `tools/list` is computed from the config alone.
- An unreachable database, or failed authentication, is reported when a tool is called: `SOURCE_UNAVAILABLE` with the reason. The next call tries again.
- `--validate` (FR-7) is the explicit connectivity check.
- SQLite files are created only if at least one tool on the source is not read-only, as in DBHub **[Fact]**, and only on first use, since startup does no database I/O. When every tool on the source is read-only, startup checks that the file exists and fails if it doesn't. The first `execute_sql` of a tool that may write makes the file; until then the other tools answer `SOURCE_UNAVAILABLE`, and `--validate` accepts that it is missing.
- A SQLite source has no pool: each call opens the file and closes it, so that no idle connection keeps it locked. A `:memory:` database lives in one connection until MeowQuery ends. In a raw `ConnectionString`, `Password`, `Mode=Memory` and `file:` URIs are refused.
- **A write that was cut off** (a killed program, or a stop during a large write) can leave a journal next to the SQLite file. Only a connection that may write can undo it. A read-only tool doesn't, since that would change the file: it answers `SOURCE_UNAVAILABLE` and says what to do. Nothing committed is lost.
- **WAL mode:** to read, SQLite needs the files `-wal` and `-shm` next to the database, and makes them if they are missing, also for a read-only tool. The database file itself stays as it is. If they can't be made, the answer is `SOURCE_UNAVAILABLE` with that reason. Over a network path WAL is not supported, as SQLite says itself: a reader can miss rows without an error.

**FR-1.5 SQL Server `integrated`.**
- Uses `Integrated Security=true` with the identity of the current process (SSPI on Windows: Kerberos, or NTLM fallback).
- On Linux/macOS it uses SqlClient's Kerberos support (requires `kinit`). This is documented but **not a v1.0 target**.
- `integrated` ships in M4 (D-22), when a domain-joined machine or the company network is available to test it.

**FR-1.6 SQL Server `ntlm` (explicit domain credentials, Windows only) [Decision D-14, D-17, D-22; mechanism is a Proposal, verified by the M4 spike].**
- **Purpose:** connect with an AD account from a Windows machine that is **not domain-joined** **[Decision D-19]**.
- **Configuration:**
  - DSN: `authentication=ntlm&domain=CORP` with the user and password in the DSN.
  - Or discrete fields: `"Authentication": "ntlm"`, `"Domain"`, `"User"`, `"Password"`.
  - `User` may be given as `DOMAIN\user`.
  - A missing domain, user or password fails startup.
- **Mechanism:**
  - Call `LogonUser(…, LOGON32_LOGON_NEW_CREDENTIALS, LOGON32_PROVIDER_WINNT50)`. This works like `runas /netonly`: the credentials are used only for outbound network authentication.
  - Open connections inside `WindowsIdentity.RunImpersonated`, with `Integrated Security=true`.
  - One token per source, kept until the process ends.
- **Pooling:** an `ntlm` source's connections are never shared with other sources or identities. SqlClient keys its pools by connection string and Windows user, and such tokens all count as the process's own user, so each source's `Application Name` holds its `Id` (spike S5). `ConnectRetryCount=0`, since a reconnect inside a command would not be impersonated.
- **Lockout:** a refused password counts towards the domain's lockout policy. Until a login has worked, logins go one at a time, and after a refused one (error 18452) calls fail with `SOURCE_UNAVAILABLE` for 5 minutes without a new try. This is an exception to "the next call tries again" (FR-1.4).
- **Non-Windows:** on Linux or macOS, `ntlm` fails startup with "`ntlm` is supported on Windows only; use `integrated` (Kerberos) or `sql`."
- **Security:**
  - NTLM is a legacy protocol that Microsoft has announced it will deprecate. The docs recommend Kerberos (`integrated`) where possible.
  - MeowQuery logs a warning when `ntlm` is used with `encrypt=false`.
  - The password is redacted everywhere (FR-9).
- **Spike fallback:** if impersonated connections prove unreliable with SqlClient pooling, disable pooling for `ntlm` sources (`Pooling=false`) and document the performance cost.

**FR-1.7 Conflict detection.** If a DSN and discrete fields disagree, startup fails and the error names both values, with passwords redacted.

**AC**
- [x] Each engine connects via DSN, raw connection string, or discrete fields.
- [ ] SQL Server connects with `integrated` on a domain-joined Windows host. (Not tried on Windows: no such machine. It works on a LocalDB instance, and through Kerberos from a Linux container in a test domain: `plan.md` 1.0.3.)
- [x] SQL Server connects with `ntlm` from a **non-domain-joined** Windows machine. `SELECT SUSER_SNAME()` returns the configured `DOMAIN\user`.
- [x] `ntlm` on Linux/macOS, or with missing credentials, fails startup with a clear message. A wrong password returns `SOURCE_UNAVAILABLE` and no password appears in any output.
- [x] PostgreSQL honours all four `sslmode` values.
- [x] With an unreachable source, startup still succeeds and `tools/list` works. Calls to that source return `SOURCE_UNAVAILABLE` with the source id, the reason and a redacted DSN. `--validate` reports it and exits non-zero.

---

**FR-1.8 SQL Server with Entra ID — v1.1 [Decision D-10].**

| `Authentication` | Who logs in | `User` | `Password` |
|---|---|---|---|
| `entra-default` | Whoever is signed in on the machine: environment variables, a managed identity, Visual Studio, `az login`, … in the order of Microsoft's `DefaultAzureCredential` | Optional: the client id of a user-assigned managed identity | – |
| `entra-managed-identity` | The machine's managed identity | Optional: the client id of a user-assigned one | – |
| `entra-service-principal` | An application | Its application (client) id | Its secret, from a variable |

- **No interactive mode.** Each new try of the agent would open another browser window, and a host that stops idle servers (FR-12.1) would ask for the login again. `az login` once, then `entra-default`.
- `Encrypt: false` is an error, because who reads the token can use it. `Domain` is an error too.
- A raw `ConnectionString` with `Authentication=Active Directory …` is passed on as it is.
- Without a token the call gives `SOURCE_UNAVAILABLE` with Microsoft's reason, and with `entra-default` the advice to run `az login`.
- `dbPrincipal` in the audit is the mode and the `User`, if any. Which person the token is of is known to Entra only.

**AC — v1.1**
- [x] Each mode gives the driver the right method, and the token reaches the server (a made-up token service and a made-up server).
- [ ] A login to a real Azure SQL database. Not tried: there is no tenant to try it on.

---

### FR-2 Built-in Tools — v1.0 (`GO` separator: v1.1)

**FR-2.1 Default tool set.**
- Each source exposes `execute_sql`, `search_objects` and `explain_sql` **[Decision D-3]**.
- If `Tools[]` contains any entry for a source, only the tools listed for that source are exposed **[Proposal]**. Sources with no entries keep the 3 defaults.

**FR-2.2 Tool naming.**
- With one source, tools keep their bare names.
- With two or more sources, names get the source suffix, e.g. `execute_sql_dev_pg`. This matches DBHub **[Fact]**.
- `ToolNameSuffix` controls this: `auto` (default, the behaviour above), `always` (suffix even with one source), or `never` (only valid with one source).
  - With `auto`, adding a second source renames every existing tool. A host that versions tools, such as MeowHub, then sees the old tools as gone and the new ones as new.
  - Use `always`, or one source per MeowQuery process (FR-12, MH-3), to keep names stable.
- Source `Id` is at most 24 characters, so `mcp__<server>__search_objects_<id>` stays within Claude Code's 64-character limit (FR-12, MH-10).
- Source `Id` matches `^[a-z0-9]+(?:[-_][a-z0-9]+)*$`: lower-case letters, digits, and single `_` or `-` between them. No `__`, no `.`, and no `_` or `-` at either end. Hosts rewrite other names: MeowHub replaces characters outside `[A-Za-z0-9_-]` with `_`, collapses `__` (its server/tool separator) and trims the ends **[Fact]**, so the name Claude Code sees would differ from MeowQuery's. Ids are unique without regard to case. A bad `Id` fails startup.

**FR-2.3 `execute_sql`**
- Input: `sql` (string, required).
- Runs one or more `;`-separated statements in order. Splitting uses an engine-aware lexer that respects strings, `[brackets]`, `"identifiers"`, comments, and PostgreSQL `$tag$` quoting.
- **SQL Server exceptions to the `;` split:** a `BEGIN … END` block, a module's body (`CREATE PROCEDURE …`), `IF …; ELSE …`, and everything from a `DECLARE` on stay one statement, because a cut would change or break them. PostgreSQL's `BEGIN ATOMIC … END` body and SQLite's `CREATE TRIGGER` also stay whole.
- **`@@ROWCOUNT`:** on a read-only tool it is always 1 after a `;`, because the escape check (FR-4.1) runs in between. On a tool that may write it is right.
- Returns one result entry per statement: `columns`, `rows`, `count` (rows returned or affected), and `truncated`. When columns are masked, `masked` names them, after `columns`.
- PostgreSQL `COPY` from `STDIN` or to `STDOUT` is an `EXECUTION_ERROR`: there is no stream to the client.
- SQL Server `PRINT` / info messages and PostgreSQL `NOTICE`s are returned in `messages`.
- Duplicate column names get the suffixes `_1`, `_2`, as in DBHub **[Fact]**: the first keeps its name. A column without a name is `column_<position>`.
- `BEGIN` / `COMMIT` / `ROLLBACK` are allowed only on tools that are not read-only. A transaction still open at the end of the call is rolled back, and `messages` says so.
- A statement that fails ends the call. The error names it, and on a tool that writes it says that the statements before it are kept.
- **SQL Server `GO`:**
  - A line with only `GO`, in any case and with a comment after it if there is one, ends the batch **[Decision D-6]**. Each batch has its own variables; all of them run on one connection, so temporary tables and `SET` stay. Inside a string or a comment it is text.
  - `GO n` and `GO;` are a `VALIDATION_ERROR`, and nothing is executed. The same line in PostgreSQL or SQLite goes to the database, which refuses it.
  - `explain_sql` takes one statement, so a `GO` between two is refused there.

**FR-2.4 `search_objects`** (progressive disclosure; same contract as DBHub **[Fact]**)

| Param | Type | Default | Notes |
|---|---|---|---|
| `object_type` | enum | required | `schema`, `table`, `view`, `column`, `procedure`, `function`, `index` |
| `pattern` | string | `%` | SQL LIKE, case-insensitive |
| `schema` | string | – | Filter |
| `table` | string | – | Requires `schema`. Only for `column` and `index` |
| `detail_level` | enum | `names` | `names`, `summary`, `full` |
| `limit` | int | 100 | Max 1000 |

Output by detail level:
- `names` returns `{name, schema}`.
- `summary` adds `column_count`, `row_count` (estimate), and `comment`.
- `full` adds `columns[]` (`name`, `type`, `nullable`, `default`, `description`, and `masked: true` where masking applies) and `indexes[]` (`name`, `columns`, `unique`, `primary`).

That is for tables and views; a view's `row_count` is `null`. The others:
- `schema` has no `schema` field. Schemas, procedures and functions add only `comment`.
- `column` and `index` also have `table`. From `summary` on they add the fields listed above for one column or index.
- On PostgreSQL, objects that belong to an extension are left out. A table never analyzed has `row_count` `null`. An identity column says so in `default`. An index on an expression shows the expression in `columns`.
- On SQLite there is one schema, `main`, with no procedures or functions. The column that is the row's own number has the type `INTEGER PRIMARY KEY`, since no index shows that it is the key.
- The envelope is `{source_id, objects, count, truncated}`, with `truncated_reason` `limit` or `size`.

| Engine | Catalogs | Comments | Row-count estimate |
|---|---|---|---|
| SQL Server | `sys.schemas`, `sys.objects`, `sys.columns`, `sys.indexes` | `sys.extended_properties` (`MS_Description`) | `sys.partitions` |
| PostgreSQL | `pg_catalog` (`pg_namespace`, `pg_class`, `pg_attribute`, `pg_index`, `pg_proc`) | `obj_description` / `col_description` | `pg_class.reltuples` |
| SQLite | `sqlite_schema`, `pragma_table_info`, `pragma_index_list`, `pragma_index_info` | Not supported | `null` (an exact count is too costly) |

**FR-2.5 `explain_sql`** **[Decision D-3, D-9]**
- Inputs:
  - `sql` (string, required).
  - `analyze` (boolean, default `false`). This parameter only appears in the schema when the tool is not read-only.

**Estimated plan (`analyze = false`):** nothing is executed. It always runs under read-only enforcement.

| Engine | Mechanism | `format` |
|---|---|---|
| SQL Server | `SET SHOWPLAN_XML ON` | `xml` |
| PostgreSQL | `EXPLAIN (FORMAT JSON) <sql>` | `json` |
| SQLite | `EXPLAIN QUERY PLAN <sql>` | `text` |

**Actual plan (`analyze = true`):** the query really executes, inside a transaction that is **always rolled back**.

| Engine | Mechanism |
|---|---|
| SQL Server | `BEGIN TRAN` → `SET STATISTICS XML ON` → `<sql>` → `SET STATISTICS XML OFF` → `ROLLBACK` |
| PostgreSQL | `BEGIN` → `EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) <sql>` → `ROLLBACK` |
| SQLite | `BEGIN` → `EXPLAIN QUERY PLAN <sql>` + timed execution → `ROLLBACK`. Returns the plan plus `elapsed_ms` and `rows`, because SQLite has no actual-plan format **[Proposal]** |

Rules for `analyze = true`:
- It is allowed only on tools that are not read-only. Otherwise the call is rejected with `READONLY_VIOLATION`.
- It accepts exactly one `SELECT` / `WITH` / `INSERT` / `UPDATE` / `DELETE` / `MERGE` statement. DDL, `EXEC`/`CALL`, transaction control and multiple statements return `VALIDATION_ERROR`.
- `QueryTimeout` applies. Result rows are discarded and never returned.
- The tool description and docs warn that rollback does not undo every side effect. Identity and sequence increments persist, and so does anything a trigger does outside the transaction.
- The audit event records `analyze: true`.

**Large plans.** A plan is returned whole up to `MaxResponseChars` (FR-4.4). The 4,000-character cell cap does not apply to `plan`. Over `MaxResponseChars`, the plan is cut and the result says `truncated: true`, `truncated_reason: "size"`:
- PostgreSQL JSON plans are cut at a node boundary, so `plan` stays valid JSON.
- SQL Server XML plans are cut as text, and the envelope stays valid JSON. The agent can ask for a narrower query.

**FR-2.6 Stable tool definitions.**
- For the same config, `tools/list` returns the same names, descriptions, schemas and annotations, in the same order, on every start.
- Descriptions contain **no tunable values or runtime state**: no row limits, timeouts, versions or connection status. Limits are reported in results instead (`truncated`, `truncated_reason`).
- The same holds for text inside input schemas: `description`, `title`, `default`, `examples`. MeowHub treats a change to any of them as a description change and holds it for approval (FR-12.1).
- A description may name the engine and the source's `Description`, which helps hosts that search tools. The source `Description` is cut to its first 200 characters there, so a long one can't break the token budget (G2).
- When masking can hide something of the source, the description of `execute_sql` says "Personal data is masked." It depends on the config alone, and a host that holds changed descriptions, such as MeowHub, so also asks the user when masking is turned off.

**AC**
- [x] With no `Tools` entries, `tools/list` returns exactly 3 tools per source, and the definitions total ≤ 400 tokens for one source.
- [x] `search_objects` returns consistent shapes across all 3 engines for each `object_type` and `detail_level`.
- [x] `execute_sql` returns one result entry per statement in a batch. `GO` ends a batch; `GO n` returns `VALIDATION_ERROR` and executes nothing (v1.1).
- [x] `explain_sql` with `analyze = false` never executes the query (checked by row counts before and after).
- [x] `analyze = true` returns runtime statistics: SQL Server XML with actual rows, PostgreSQL JSON with `Actual Rows`, SQLite `elapsed_ms` and `rows`. Data is unchanged after `UPDATE`/`DELETE` on all 3 engines.
- [x] `analyze = true` on a read-only tool returns `READONLY_VIOLATION`.

---

### FR-3 Custom Tools — **later** (D-27)

- **Definition:** `Name` (unique, must not collide with built-ins), `Description`, `Source`, and `Statement` (parameterized SQL).
- **Parameters:** `Name`, `Type` (`string`, `integer`, `float`, `boolean`, `array`) and `Description`, plus optional `Required` (default `true`), `Default`, `AllowedValues`, `MinValue`/`MaxValue`, `MaxLength`, and `Items`.
- **Placeholders:** SQL Server `@p1` or `@name`; PostgreSQL `$1` or `@name`; SQLite `?`, `$name`, `@name` or `:name`. These follow DBHub's conventions **[Fact]**.
- **Binding only.** Values are always bound as `DbParameter`. Arrays bind as:
  - PostgreSQL: native arrays (`= ANY($1)`).
  - SQL Server: JSON with `OPENJSON`.
  - SQLite: JSON with `json_each`.
- **Startup validation:** placeholder and parameter counts must match, types must be valid, and defaults must satisfy the constraints. Any violation fails startup.
- **Per-tool options:** `ReadOnly`, `MaxRows`, `QueryTimeout` and `Masking` (opt-out for trusted statements, recorded in audit).

**AC**
- [ ] Invalid input is rejected with `VALIDATION_ERROR` before any DB round-trip.
- [ ] A SQL-injection corpus passed through string parameters never changes query structure.
- [ ] Misconfigured tools prevent startup with a clear message.

---

### FR-4 Guardrails — v1.0

**FR-4.1 Read-only mode.**
- `ReadOnly` is set per tool. The default is `false`, and `--readonly` forces it on for every tool.
- Enforcement has two layers.

- **Layer 1, statement classifier:**
  - An engine-aware tokenizer strips comments and literals, splits statements, and checks each statement against an allow-list.
  - Allowed on all engines: `SELECT`, `WITH` (with no data-modifying CTE or statement), and `VALUES`.
  - Allowed per engine:
    - SQL Server: `sp_columns` and the built-in `sp_help…` procedures, **by exact name** and with plain arguments only. A pattern is not enough: anyone can create a procedure called `sp_help_mine`.
    - PostgreSQL: `SHOW`, `TABLE`, `EXPLAIN` (without `ANALYZE`). On SQL Server, `EXPLAIN` alone would call a procedure of that name.
    - SQLite: an allow-list of read-only `PRAGMA`s, without a value unless it names what to look up (`table_info(t)`), and `EXPLAIN` of a query or a write, which runs nothing.
  - Rejected:
    - `SELECT … INTO`, `EXEC`/`CALL` (except allow-listed system procedures), and session `SET` statements that change read-only state.
    - `COPY … FROM`, `ATTACH`, `VACUUM`.
    - All DDL, DML and DCL.
    - SQL Server: `OPENROWSET`, `OPENQUERY`, `OPENDATASOURCE`, `NEXT VALUE FOR`.
    - PostgreSQL: calls to functions that act outside the transaction or run SQL held in a string (`set_config`, `pg_terminate_backend`, `dblink…`, `lo_export`, `nextval`, `query_to_xml`, `ts_stat`, `pg_copy_…_replication_slot`…). This list is best effort. Names written as `U&"…"` are refused, since their escapes could spell any of these.
    - PostgreSQL: in a statement with `WITH`, a column called `insert`, `update`, `delete` or `merge` needs quotes when a word follows it.
    - SQLite: `load_extension()`, `fts3_tokenizer()`.
  - **SQLite, on every tool, read-only or not:** `PRAGMA hard_heap_limit`, `soft_heap_limit`, `temp_store_directory` and `data_store_directory` change the whole MeowQuery process, and the first can make every later call fail. SQL with a NUL character hangs the driver. Both give `VALIDATION_ERROR`.
  - **T-SQL needs no `;` between statements** (`SELECT 1 DELETE t` is two), so a refused reserved word is refused wherever it stands outside quotes, strings and comments. A number that runs into a word (`1INSERT`) gives `VALIDATION_ERROR`.
- **Layer 2, engine enforcement:**

| Engine | Mechanism | Caveat |
|---|---|---|
| PostgreSQL | `BEGIN TRANSACTION READ ONLY` … `ROLLBACK` around each statement, so that nothing a statement does to its transaction reaches the next one. The server takes one statement at a time (extended protocol) | Strong |
| SQL Server | Explicit transaction that is always rolled back. `CURRENT_TRANSACTION_ID()` and `@@TRANCOUNT` are read on the same connection before and after the user's batch, to detect SQL that left the transaction (see "Escape check" below) **[Proposal]** | Weaker. A `COMMIT` or `ROLLBACK` inside the user's SQL ends the transaction, and what follows is saved. `DBCC FREEPROCCACHE`/`DROPCLEANBUFFERS` and `CHECKPOINT` act outside it. Identity values stay used. `ApplicationIntent=ReadOnly` does nothing without an availability group. **Layer 1 is the primary defense**: it rejects transaction control, `EXEC`/`sp_executesql` and everything off the allow-list (spike S2, `docs/spikes/s2-sqlserver-readonly.md`) |
| SQLite | Separate connection with `Mode=ReadOnly` + `PRAGMA query_only = ON`, and no attached databases (`SQLITE_LIMIT_ATTACHED` 0), which also stops `VACUUM INTO` (spike S6). A `:memory:` database has only the last two | Strong |

- **Escape check on SQL Server [Proposal]**, after each statement, so that nothing more runs after an escape, and before the rollback. It detects an escape after the fact and does not prevent one:

| Batch | Transaction id | `@@TRANCOUNT` after | Result |
|---|---|---|---|
| Any | Same | ≥ 1 | Normal result or error |
| Succeeded | Changed | Any | `READONLY_VIOLATION`; connection discarded; recorded in the audit |
| Failed | Changed | ≥ 1 | `READONLY_VIOLATION`; connection discarded; recorded in the audit |
| Failed | Changed | 0 | The database's own error; connection discarded. An ordinary error can roll the transaction back by itself (a failed conversion, or any error under `XACT_ABORT`), so this is not proof of an escape. `COMMIT; INSERT …` followed by such an error is therefore **not** detected here: layer 1 has to stop it |

- **Docs must say:** read-only mode is "a guardrail, not a permission boundary". This is DBHub's wording **[Fact]**. Use a least-privilege login where it matters.

**FR-4.2 Row limit.**
- `MaxRows` defaults to **400** for every tool **[Decision D-4]**. It can be overridden per source, per tool, or with `--max-rows`. `0` means unlimited.
- MeowQuery reads up to `MaxRows + 1` rows. If the extra row exists, it sets `truncated: true`, stops reading and cancels the command. This is the DBHub probe-row approach **[Fact]**.
- **A statement that may write is not cancelled** (such as `INSERT … OUTPUT`, or a procedure): cancelling would undo or skip its work. Its remaining rows are read and dropped, within the query timeout. The same goes for a `SELECT` on a writable tool while a transaction is open: with `XACT_ABORT ON`, cancelling it would undo the transaction, and the statements after it would run outside any.
- **On PostgreSQL a `SELECT` can write, through a function**, which a view or an operator may hide. On a writable tool, MeowQuery asks the server at the row limit, on a second connection. The `SELECT` is run to its end if it has written so far, if it names a `volatile` function from outside `pg_catalog`, or if there is no answer.
- **A connection that ran anything but reads on a writable tool is closed, not reused**, so that an open transaction, `EXECUTE AS` or a `SET` cannot reach the next call.
- The user's own `TOP` / `LIMIT` is respected.

**FR-4.3 Timeouts.**
- `QueryTimeout` defaults to **40 s** **[Decision D-5]**. It is enforced through a `CancellationToken` that cancels the running command (`DbCommand.CommandTimeout` counts per command, so it is turned off), and on PostgreSQL also with `statement_timeout`, 1 s longer, set for the session at the start of the call. That one is for when MeowQuery is gone and can no longer cancel.
- It covers the whole call, not each statement.
- On SQLite a lock held by another program is waited for within the same limit. Inside a `BEGIN` it is an error after 1 s, since both programs could be waiting for each other.
- `ConnectionTimeout` defaults to 15 s **[Assumption A-4]**.
- On timeout, MeowQuery cancels the command, discards the connection and returns `TIMEOUT`.

**FR-4.4 Response size cap.**
- A tool's text output is capped at **80,000 characters** by default, which is about 20,000 tokens at 4 characters per token (`MaxResponseChars`, configurable) **[Proposal]**. The cap stays below MeowHub's 25,000-token response cap **[Fact]** and Claude Code's MCP output limit (FR-12, MH-7).
- **Row-aware truncation:** when the next row would pass the cap, MeowQuery stops adding rows and sets `truncated: true` and `truncated_reason: "size"`. Row-limit truncation sets `truncated_reason: "max_rows"`. The output is always valid JSON, never cut mid-value.
- Cell values longer than 4,000 characters are shortened with a `…[truncated N chars]` marker.
- PostgreSQL values are read as the text the server writes, since .NET has no type for many of them (`NaN`, long `numeric`, `interval`, composites). Numbers, booleans and arrays become JSON ones; timestamps get ISO 8601's `T` and full offset.
- Binary values are returned as `<binary:N bytes>`.
- `sql` in a result entry is shortened after 500 characters. Statements and messages that no longer fit are counted in `statements_left_out` and `messages_left_out`.
- A number that a JSON reader would round (past 2^53, or a decimal with too many digits) is returned as a string.
- A value the driver can't read becomes `<unreadable: type>` and doesn't fail the query. A database's error message is shortened like a cell.

**AC**
- [x] A read-only corpus of ≥ 200 write and bypass attempts per engine yields zero successful writes. It includes comment-hidden DML, data-modifying CTEs, `SELECT INTO`, stacked statements, and case/unicode tricks.
- [x] With defaults, a 1,000-row query returns 400 rows and `truncated: true`. `truncated` is `true` only when rows were actually dropped.
- [x] A 400-row × 50-column result stays under 80,000 characters with `truncated_reason: "size"`, and the output is valid JSON.
- [x] With defaults, a query sleeping 60 s returns `TIMEOUT` after about 40 s.

---

### FR-5 Configuration — v1.0

**FR-5.1 Sources of configuration.**
- `--config <path>` loads a JSON file through `Microsoft.Extensions.Configuration`. No file is auto-discovered, which matches DBHub **[Fact]**.
- `--dsn <dsn>`, optionally with `--id`, defines a single source with no file. `--dsn` and `--config` cannot be combined. A flag given on the command line wins over the other one's environment variable; the two variables together are an error.

**FR-5.2 Precedence:** CLI flags > env vars (`MEOWQUERY__Section__Key`) > config file > built-in defaults.

**FR-5.3 Interpolation.**
- `${VAR}` is replaced from the environment in any string value.
- An unset variable fails startup and names the variable, as in DBHub **[Fact]**.
- `${VAR:-default}` supplies a default, also when the variable is set but empty.
- **In a DSN**, a variable inside the user or password part is taken as it is, whatever characters it holds: don't percent-encode it. The user and the password need a variable each. Text written in the DSN itself, or a variable that holds the whole DSN, is percent-encoded as usual.
- A raw `ConnectionString` gets the value as it is. Quote it there if it can hold a `;`.

**FR-5.4 Validation.**
- Everything is validated at startup: schema, enums, ranges, references, name uniqueness, masking rule syntax.
- An unknown setting is an error, so a misspelt `ReadOnly` can't pass unseen. So is an on/off, number or choice setting that is there but empty: an empty `ReadOnly` must not mean `false`. `MEOWQUERY_READONLY` follows the same rule.
- All errors are reported together. A message shows a value as written in the config, before `${VAR}` is replaced, and never repeats a part of a wrong DSN.
- `--validate` checks the config and connectivity, then exits non-zero on any error.
- `--validate` also warns, without changing the exit code, when every SQL tool of a source is read-only but its login may write (R-1). SQL Server: `INSERT`, `UPDATE`, `DELETE` or `ALTER` on the database, a schema or a table. PostgreSQL: a superuser, or a right to write to a table or column. Not checked on SQLite, whose file is opened read-only.

**FR-5.5 Example (`meowquery.json`, v1.0):**

```json
{
  "Defaults": {
    "MaxRows": 400,
    "QueryTimeout": 40,
    "ConnectionTimeout": 15
  },
  "Sources": [
    {
      "Id": "dev_sql",
      "Description": "Local SQL Server, Windows Integrated auth",
      "Dsn": "sqlserver://localhost:1433/Sales?authentication=integrated&encrypt=true&trustServerCertificate=true"
    },
    {
      "Id": "shared_sql",
      "Description": "Shared dev SQL Server via NTLM from a non-domain-joined laptop",
      "Type": "sqlserver",
      "Host": "sql-dev.corp.local",
      "Port": 1433,
      "Database": "Sales",
      "Authentication": "ntlm",
      "Domain": "CORP",
      "User": "${CORP_USER}",
      "Password": "${CORP_PASSWORD}",
      "Encrypt": true
    },
    {
      "Id": "dev_pg",
      "Dsn": "postgres://${PG_USER}:${PG_PASSWORD}@localhost:5432/app?sslmode=disable"
    },
    {
      "Id": "local",
      "Dsn": "sqlite:///./data/dev.db"
    }
  ],
  "Tools": [
    { "Name": "execute_sql", "Source": "shared_sql", "ReadOnly": true },
    { "Name": "search_objects", "Source": "shared_sql" },
    { "Name": "explain_sql", "Source": "shared_sql", "ReadOnly": true }
  ],
  "Masking": {
    "Enabled": true,
    "HashSalt": "${MASKING_SALT:-dev-salt}",
    "Presets": ["pii"],
    "Rules": [
      { "Match": "*.dbo.Customers.Phone", "Strategy": "partial", "KeepLast": 4 },
      { "Match": "*.dbo.Customers.NationalId", "Strategy": "full" }
    ],
    "Exclude": [
      { "Match": "*.dbo.Products.Name" }
    ]
  },
  "Audit": {
    "Enabled": true,
    "Directory": "./logs",
    "RollingInterval": "Day",
    "MaxFileSizeMB": 100,
    "RetainedFileCount": 30,
    "SqlText": "redact-literals"
  }
}
```
In this example:
- `dev_sql`, `dev_pg` and `local` have no `Tools` entries, so they get the 3 default tools (write-enabled, so `analyze` works).
- `shared_sql` is read-only, so it gets estimated plans only.

**AC**
- [x] The example loads with zero errors when the referenced env vars are set. An unset `${VAR}` without a default fails startup and names the variable.
- [x] An env override (e.g. `MEOWQUERY__Defaults__QueryTimeout=5`) takes effect.

---

### FR-6 Transport — v1.0

- **stdio only** **[Decision D-16]**. The coding agent spawns `meowquery`, and the two talk JSON-RPC over stdin/stdout.
- Implementation uses the official MCP C# SDK (`ModelContextProtocol`) **[Assumption A-3]**.
- **Only protocol messages may be written to stdout.** All logs and diagnostics go to stderr.
- MeowQuery opens no network listener.
- MCP cancellation notifications (`notifications/cancelled`) propagate to `DbCommand.Cancel()`.
- **Graceful stop:** when stdin reaches end of input, MeowQuery does the following and exits with code 0 **within 1 second**:
  1. Cancels in-flight commands.
  2. Flushes the audit file.
  3. Closes its connections.

  Hosts close stdin to stop a server. MeowHub kills the process 2 s after that **[Fact]**.
- Ctrl+C and SIGTERM take the same path.

**AC**
- [x] Works with Claude Code, directly and through MeowHub. Client setup snippets are in the README. Cursor and VS Code (Copilot agent mode) are checked when the team pilot starts (§5.1).
- [x] An automated test confirms that nothing but protocol messages is written to stdout, including during startup errors.
- [x] Closing stdin during a running 30 s query ends the process with exit code 0 in under 1 s, and the audit file holds the call.

---

### FR-7 CLI — v1.0

| Flag | Env | Default | Description |
|---|---|---|---|
| `--config <path>` | `MEOWQUERY_CONFIG` | – | JSON config file |
| `--dsn <dsn>` | `MEOWQUERY_DSN` | – | Single-source shortcut |
| `--id <id>` | `MEOWQUERY_ID` | `default` | Source id for `--dsn` |
| `--readonly` | `MEOWQUERY_READONLY` | `false` | Force all tools read-only |
| `--max-rows <n>` | `MEOWQUERY_MAX_ROWS` | `400` | Default row cap (`0` = unlimited) |
| `--query-timeout <s>` | `MEOWQUERY_QUERY_TIMEOUT` | `40` | Default query timeout |
| `--demo` | – | `false` | Bundled SQLite sample DB, read-only. Not with `--config`, `--dsn` or `--id` |
| `--validate` | – | – | Validate config and connectivity, then exit: 0 when all is well, 1 when a source can't be reached, 2 for a config error |
| `--log-level <level>` | `MEOWQUERY_LOG_LEVEL` | `Information` | stderr log level |
| `--version`, `-v` | – | – | Print version |

**AC**
- [x] `--help` lists all flags. `--validate` exits non-zero on any error.

---

### FR-8 Demo Mode — v1.0

`--demo` starts a bundled SQLite sample database with no other configuration. The sample has about 10 tables (employees, customers, orders) with **fake** PII, and `pii` masking is enabled so it can be demonstrated. It is built in memory at its first use from `demo/demo.sql`, a script inside the package, so it leaves no file behind. Its tools are read-only, and sources in the environment are ignored.

**AC**
- [x] `meowquery --demo` works with the .NET tool installed from a local feed (M5). `dnx MeowQuery --demo` and the self-contained binary are checked when they ship (§5.1).

---

### FR-9 Responses, Errors and Logging — v1.0

**FR-9.1 Envelope.** The shape follows DBHub **[Fact]**. Rows are compact arrays with a single `columns` header, to save tokens **[Proposal]**.

**MCP result mapping (v1.0) [Proposal]:**
- Every result is **one `text` content block** holding the compact JSON envelope.
- There is no `structuredContent` and no `outputSchema` in v1.0. That halves the payload, and MeowHub passes text through unchanged **[Fact]**.
- A failed call (`success: false`) also sets MCP **`isError: true`**, so hosts and clients count it as a tool error.
- Protocol-level errors (an unknown tool, malformed arguments) are JSON-RPC errors, as the SDK produces them.

```json
{ "success": true,
  "data": { "source_id": "dev_sql",
            "statements": [ { "sql": "SELECT Id, Email FROM dbo.Customers", "columns": ["Id","Email"], "masked": ["Email"], "rows": [[1,"j***@acme.com"]], "count": 1, "truncated": false } ],
            "messages": [] } }
```

```json
{ "success": false, "error": "Write statements are not allowed on read-only tool 'execute_sql_shared_sql'.", "code": "READONLY_VIOLATION" }
```

**FR-9.2 Error codes:**

| Code | Meaning |
|---|---|
| `VALIDATION_ERROR` | Bad input, unsupported statement (e.g. `GO 5`) |
| `READONLY_VIOLATION` | Write rejected on a read-only tool (classifier or engine) |
| `TIMEOUT` | Query or connection timeout |
| `SOURCE_UNAVAILABLE` | Cannot connect or authenticate |
| `EXECUTION_ERROR` | Database error |
| `INTERNAL_ERROR` | Unexpected error (details in stderr logs only) |
| `MASKING_VIOLATION` | Strict masking refused the query (v1.1). Nothing was executed, unless the error says so |

**FR-9.3 Logging.**
- Structured logs via `Microsoft.Extensions.Logging`, written to stderr.
- Passwords and connection-string secrets are always redacted.

**AC**
- [x] Every failure path returns one of these codes.
- [x] No password appears in any log, even at `Trace` level (grep test).

---

### FR-10 PII Data Masking — v1.0 best-effort, v1.1 strict

**FR-10.1 Scope: PII only [Decision D-8].**
- Masking targets data that identifies a person.
- Not masked: business-sensitive non-personal data, and free-text content scanning.
- Compliance-specific behaviour is out of scope, because no compliance requirements have been stated.

**FR-10.2 How PII columns are identified (v1.0):**
1. **Explicit rules.** `Masking.Rules[]`, where `Match` is `source.schema.table.column` with `*` globs (case-insensitive; SQLite schema = `main`). When several rules match, the most specific wins.
2. **`pii` preset** (opt-in via `"Presets": ["pii"]`) **[Proposal]**. It matches column names case-insensitively, ignoring `_`, `-` and spaces. It is conservative by design.

| Category | Column-name patterns (examples) | Strategy |
|---|---|---|
| Email | `email`, `email_address`, `*_email` | `email` |
| Phone | `phone`, `phone_number`, `mobile`, `*_phone` | `partial` (last 4) |
| Government ID | `ssn`, `national_id`, `passport_number`, `tax_id`, `citizen_id`, `id_card_number` | `full` |
| Person name | `first_name`, `last_name`, `full_name`, `middle_name`, `customer_name`, `contact_name` | `partial` (first 1) |
| Date of birth | `dob`, `date_of_birth`, `birth_date`, `birthday` | `redact-type` |
| Postal address | `street_address`, `address_line1`, `address_line2`, `home_address`, `postal_code`, `zip_code` | `full` |
| Network identifiers | `ip_address`, `client_ip` | `full` |
| Payment card | `card_number`, `credit_card`, `pan` | `partial` (last 4) |

3. **`pii-vi` preset** (opt-in, next to or instead of `pii`). Vietnamese names of the same categories, plus social and health insurance numbers, licence plates and bank accounts. A name is read as words without their marks, so `HoTenKhachHang`, `ho_ten_khach_hang` and `Họ tên khách hàng` are the same, and a term must be whole words of it. PostgreSQL turns an unquoted `SoDienThoaiKhachHang` into one word, so there a longer term also counts as the beginning of the name, after `so` too. Names about such a value are left out (`LoaiCCCD`, `DiaChiId`, `CCCDNgayCap`), and so is a bare `Ten`. It is a preset of its own, so that nobody's `pii` begins to hide or refuse more.
4. **`Exclude[]`** removes preset false positives. It never overrides an explicit rule.

Precedence: rules, then `pii`, then `pii-vi`. Database classification (FR-10.6, later) would come between them.

**FR-10.3 Strategies:**

| Strategy | Example |
|---|---|
| `full` | `123-45-6789` → `***` |
| `partial` | `0912345678` → `******5678` (`KeepFirst`, `KeepLast`) |
| `email` | `john.doe@acme.com` → `j***@acme.com` |
| `hash` | `42` → `h:9f86d0…` (HMAC-SHA256 with `HashSalt`; deterministic, so values can still be joined and grouped) |
| `null` | → `null` |
| `redact-type` | → `<masked:date>` |

**FR-10.4 Application (both modes, and all of best-effort).**
- Masking is applied to `execute_sql` result sets after fetch and before serialization.
- Columns are resolved to their table where the engine can say it (spike S4). SQL Server: `sys.dm_exec_describe_first_result_set`, asked before the statement, which names both a view and the table behind it. PostgreSQL: the table and column ids that come with the result, with names kept for at most a minute; a view is named as itself. If that lookup fails, the column is masked whole. SQLite: `sqlite3_column_table_name` and `_origin_name`, which name the table behind a view but not the view, so when the SQL names a view, rules match by the column's name too.
- Otherwise, and for temporary tables and PostgreSQL's views, rules match by the column's name. A rule with `*` as its column then counts only if its schema and table are `*` too, or it would mask every expression.
- The most specific rule has the most parts without `*`, then the most other characters, then comes first in the config.
- `search_objects` at `full` detail marks matching columns `masked: true`.
- **Known limitations of `best-effort`**, which strict mode (FR-10.5) closes:
  - Expressions bypass masking, e.g. `UPPER(email)`, `email + ''`, `CAST(...)`. So do predicates used for inference, such as `WHERE email LIKE 'a%'`.
  - On SQLite a `UNION` is matched by its first `SELECT` only.
  - `UNION`, and on SQL Server the second and later result sets of one statement, match by the name in the result only.
  - DB error messages are not redacted.
- Startup warns when masking is enabled without rules or presets, and when there are some but it is not enabled, so nobody takes unmasked rows for masked ones.
- When masking is enabled, startup logs a notice: in strict mode that masking is a guardrail and not access control, in best-effort mode not to use it with real PII.

**FR-10.5 Strict mode — v1.1.**
- `Masking.Mode`: `strict` (default) or `best-effort`, which is v1.0's behaviour.
- **Principle: what can't be followed is refused.** Before anything runs, every statement of the call is read. One that names nothing masked is left alone. One that does is followed through `FROM`, joins, subqueries, CTEs and `UNION ALL`, and is refused with `MASKING_VIOLATION` where a masked column is used in another way than below, or where the reader doesn't know the syntax. After a statement that may have changed tables or views, the rest is read again.
- **Allowed with a masked column:** as a plain column of the result, renamed or not (masked); `SELECT *` (masked); `COUNT(col)`; `col IS [NOT] NULL`; `UNION ALL`; anything in the select list of `EXISTS (SELECT …)`; `INSERT … VALUES`.
- **Refused:** expressions, casts, functions; `WHERE`, `JOIN`, `ORDER BY`, `GROUP BY`, `HAVING`, windows; `DISTINCT`, `UNION`, `INTERSECT`, `EXCEPT`, which compare values; `FOR JSON` / `FOR XML`; copies to where the column isn't masked (`INSERT … SELECT`, `SELECT INTO`, `CREATE TABLE AS`, `OUTPUT … INTO`, `SET` to another column, variables); renaming; `CHECK` and indexes on expressions; `MERGE`, `IF`, `WHILE`, cursors and triggers that name masked data.
- **Lineage:** columns of views, computed columns, synonyms, partitions, inherited tables, history tables and SQLite's full-text tables are masked when what is behind them is. A view whose definition can't be read counts as masked whole; on SQL Server `GRANT VIEW DEFINITION` helps. `Exclude` on the view's column says otherwise.
- **Functions and procedures** are refused when their text names masked data, runs SQL put together at run time, or can't be read.
- **Names that show data or SQL of others** are refused when the database has masked columns: column statistics, page and log readers, the running or cached SQL of other sessions, `sp_executesql`, `query_to_xml`, `dblink`, … . So are SQL Server's other databases and linked servers, whose tables are not known here.
- **Messages:** errors, `PRINT` and `NOTICE` of a statement that names masked data lose quoted values, key values and e-mail addresses, unless they stand in the call's own SQL or are names of the database.
- It holds for `execute_sql` and `explain_sql`. In `search_objects` the `masked` flag still goes by the column's own name or rule: a view's column that is masked only through what is behind it has no flag.
- **What it can't do:** know PII in a column that no rule names; stop guessing through what is not masked (row counts of a filter on another column, timing); undo what someone with DDL rights does in another session while a call runs.
- **Docs must say:** masking is a guardrail. For defense in depth, also use database-native controls: SQL Server Dynamic Data Masking or column permissions, and PostgreSQL views or column privileges.

**FR-10.6 PII from database classification metadata — later (D-27) [Decision D-11; details are Proposal].**

| Engine | Metadata | PII by default |
|---|---|---|
| SQL Server | `sys.sensitivity_classifications` (2019+ / Azure SQL). Fallback: extended properties `sys_information_type_name` / `sys_sensitivity_label_name` | `information_type` in `Name`, `Contact Info`, `National ID`, `SSN`, `Date Of Birth`, `Credit Card`, `Health`, `Networking`. Not PII: `Credentials`, `Financial`, `Banking`, `Other` |
| PostgreSQL | `pg_seclabels` column labels (requires a label provider, e.g. PostgreSQL Anonymizer `anon`) | Labels from `Providers` (default `["anon"]`) matching `LabelPattern` (default `(?i)\bpii\b|personal|MASKED WITH`) |
| SQLite | None | n/a |

- Configured as `Masking.Classification`: `Enabled` (default on when masking is enabled), `DefaultStrategy` (`full`), `Map[]` (strategy per information type or label), `RefreshMinutes` (10), and `Required` (default `false`).
- If the metadata can't be read, MeowQuery logs a warning, writes a `classification_unavailable` audit event, and continues with rules and preset. With `Required: true`, startup fails instead.
- Precedence: rules, then classification, then preset.

**AC — v1.0**
- [x] With `Presets: ["pii"]`, every column in a PII fixture schema (one per category, all 3 engines) is masked in `execute_sql` output. Non-PII fixtures (`Products.Name`, `Orders.Total`) are not.
- [x] Each strategy produces the specified output. `hash` gives the same result across calls and restarts.
- [x] `Exclude[]` entries are never masked by the preset.
- [x] Masked values never appear in the audit log or stderr logs.
- [x] Masking adds ≤ 10% latency on a 1,000-row × 20-column result, SQL Server excepted (D-26). (PostgreSQL and SQLite: met. SQL Server: about 1.3 ms more, for asking where the columns come from, which is 23% of a 6 ms call to a local container. Numbers in `plan.md` M3.1.)

**AC — v1.1**
- [x] In strict mode, a bypass corpus of ≥ 50 patterns per engine is blocked or masked. (114 to 131 per engine, `tests/corpus/masking-*.txt`. Each is first run on the engine itself, so that none passes by being invalid.)
- [x] The latency limit above does not apply to strict mode (D-28). The database is asked on each call whether its tables changed, which is a fixed time and not a share: about 0.3 to 0.5 ms (SQLite), 0.6 to 1 ms (PostgreSQL) and 1.8 to 3.3 ms (SQL Server) on top of best-effort, on local databases. Against no masking, a 1,000-row call of 5 to 9 ms takes 13 to 15% (SQLite), 16 to 23% (PostgreSQL) and 48 to 56% (SQL Server) longer. Numbers in `plan.md`, v1.1.

**AC — FR-10.6 (later)**
- [ ] SQL Server columns classified with a PII information type are masked with no rule. `Credentials` and `Financial` columns are not.
- [ ] PostgreSQL columns with a matching `SECURITY LABEL` are masked (test image with a label provider).
- [ ] Missing classification permissions produce a warning and an audit event, or a startup failure when `Required: true`.

---

### FR-11 Audit Logging — v1.0, extensions later

**FR-11.1 Events (v1.0).**
- Exactly **one `tool_call` event per tool call**, including blocked and failed calls. The `outcome` field says which: `success`, `error:<CODE>` or `blocked:<CODE>`.
- Additional events: `startup` (records the version, sources, and auth mode with account name only), `shutdown` (with the number of lost events), `config_error` (only when the config could be read and its `Audit` section is right; not for `--validate`).

**FR-11.2 Event schema (JSON Lines, v1.0):**

```json
{
  "timestamp": "2026-12-21T08:15:30.123Z",
  "eventId": "01JF8Z…",
  "eventType": "tool_call",
  "correlationId": "17",
  "principal": "os:CORP\\jdoe",
  "dbPrincipal": "sql:app_reader",
  "clientInfo": { "name": "MeowHub", "version": "0.2.0" },
  "endClient": "claude-code",
  "callId": "toolu_01K2Y4WT8LXCepwj22JxUYzb",
  "tool": "execute_sql_dev_sql",
  "source": "dev_sql",
  "readOnly": false,
  "analyze": null,
  "statementHash": "sha256:…",
  "sqlText": "SELECT Id, Email FROM dbo.Customers WHERE Id = ?",
  "outcome": "success",
  "rowsReturned": 1,
  "rowsAffected": null,
  "truncated": false,
  "maskedColumns": ["dbo.Customers.Email"],
  "durationMs": 42,
  "serverVersion": "1.0.0"
}
```
- `timestamp` is when the call began. `eventId` is a UUIDv7, which sorts by time.
- `sqlText` has the configured passwords replaced. A `search_objects` call has neither `sqlText` nor `statementHash`.
- A call to a tool that doesn't exist is an event too, with `source: null`.
- `principal` is the OS user running MeowQuery **[Assumption A-6]**.
- `dbPrincipal` is the account the source connects as, with no secret: `sql:<user>`, `integrated:<OS user>`, `ntlm:<DOMAIN\user>`, `entra-…[:<User>]` (FR-1.8), `pg:<user>`, or `null` for SQLite. With `ntlm` it differs from `principal`.
- `correlationId` is the MCP request id.
- `clientInfo` comes from MCP `initialize`. Behind a gateway it is the gateway's client, not the end client. Under MeowHub it is always `MeowHub <version>` **[Fact]**.
- `endClient` is the client behind the gateway, from the request's `_meta` key `meowhub/client` (FR-12.1), cut at 100 characters; `null` when absent. It is what that client says of itself: for the log only, never for access.
- `callId` is the client's own id of the call, from the request's `_meta` key `claudecode/toolUseId`, directly or through a gateway (FR-12.1). It is the id of the call in Claude Code's transcript, so MeowHub can find the session that made the call. Only 1 to 128 ASCII letters, digits, `_` and `-` are taken; anything else, or none, is `null`. It is never cut, since part of an id finds nothing. Like `endClient`, it is for the log only, never for access.
- `SqlText` modes:
  - `redact-literals` (default since 1.2.0; before, `full` was): strings become `'?'`, numbers `?`, comments are left out. Text in double quotes is a name to the lexer and stays. SQL that can't be read is stored as its hash only.
  - `full`: as it was sent, and a value that the agent writes in it is too.
  - `hash-only`.

**FR-11.3 Sink and delivery (v1.0).**
- **JSONL file sink only.** There is no SQLite or database sink **[Decision D-13]**.
- Files roll by day and/or size, with retention by file count. The default directory is the OS app-data folder (`%LOCALAPPDATA%\MeowQuery\audit`, `~/.local/share/meowquery/audit`) **[Proposal]**.
- Files are named `meowquery-audit-<UTC day>.jsonl`, then `.1`, `.2`… Each process holds a file of its own, since two hosts may use one directory. Only files with such names are ever deleted.
- A relative `Audit.Directory` resolves against the config file's directory, as SQLite paths do (FR-1.2), never against the CWD. Hosts choose the CWD: under MeowHub it is `%USERPROFILE%`.
- Writes go through a bounded channel (capacity 10,000) to a single writer that **flushes after every event**. A host that kills the process, such as MeowHub after its 2 s stop grace, loses at most the event being written.
- **Fail-open:** if the channel is full or the file can't be written, the event is dropped, a drop counter is incremented, and a warning is logged to stderr. Pending events are flushed on graceful stop (FR-6).
- Audit is never written to stdout.

**FR-11.4 Later (D-27).** (`blocked:MASKING_VIOLATION` is in v1.1.)
- `FailurePolicy: fail-closed`, which rejects tool calls while the sink is failing.
- New event: `classification_unavailable`.
- Custom-tool `parameters`, redacted by default.

**AC — v1.0**
- [x] N tool calls produce exactly N `tool_call` events, covering success, error and blocked outcomes.
- [x] No passwords or masked values appear in audit output (automated test).
- [x] Rotation by day and by size works, and retention deletes old files.
- [x] Audit overhead is ≤ 2 ms p95 per call. An unwritable directory does not block tool calls (fail-open).

---

### FR-12 MeowHub Compatibility — v1.0 [Decision D-20]

MeowHub is the owner's Windows workspace app. Its MCP gateway can run a local stdio MCP server and expose that server's tools to Claude Code over its local endpoint `/mcp/{server}`. MeowQuery must work well as such a server.

**FR-12.1 MeowHub behaviour that affects MeowQuery [Fact]**

Source: the MeowHub repo at commit `72a99a7` (2026-12-23; v0.3.0, M8 done, M9 under way): `docs/design/mcp-gateway.md` §5.2, §6, §9, §10; `docs/product/mcp.md` (MC-9, MC-11, MC-18, MC-20, MC-21); `docs/plan/M4b.md`; `docs/spikes/m4b-stdio.md`; `src/MeowHub.Mcp/Runtime/{ToolPipeline,StdioProcessHost,StdioCommand,SecretMasker,GatewayOptions}.cs`; `src/MeowHub.Mcp/Registry/{Names,Diffs}.cs`. First checked at `036e01b`, then at `9fa3740` and `fac3957`. The re-check at `72a99a7` read the changes since `fac3957` to the docs and the code concerned; MeowHub's tests were not run.

| Area | MeowHub behaviour |
|---|---|
| Launch | Starts its own `Process` in a Job Object of its own, never elevated. A bare command is resolved on `PATH` with `PATHEXT`. A `.cmd`/`.bat` runs through `cmd.exe` and **refuses arguments containing `" & \| < > ^ % ! ( )`**. The working folder defaults to the user's profile. The environment is MeowHub's own, plus the config's `env`, plus `secretEnv` values read from its vault |
| Discovery | Import runs a separate short-lived process for `tools/list`. Every later start lists the tools again and diffs them. **New tools start disabled.** Removed tools are marked "gone upstream". Changes are classed as follows:<br>• **non-breaking**, applied by itself: a new optional parameter.<br>• **description**, held for approval while the approved version keeps running: a changed name, title, description or annotations, or changed text in the schema (`description`, `title`, `examples`, `default`, `$comment`).<br>• **breaking**, held and the tool marked stale: a parameter removed or retyped, or a new required parameter |
| Lifecycle | Started on the first call (start timeout 60 s). Stopped after 10 idle minutes (checked every 30 s). **Stop = the client is disposed (pending calls cancelled), stdin closed, then 2 s grace, then the job is killed.** After a crash, backoff of 1 s, 5 s and 30 s, then Failed. **At most 8 servers run at once:** a ninth start stops an idle one, and when none is idle the call fails with "8 local servers are busy already". The 8 and the 10 minutes are fixed values, not settings |
| Tool timeout | **30 s by default**. It can be overridden per tool (1 s to 10 min). Claude Code drops a call after 60 s without a byte, so MeowHub begins the answer after 5 s and a longer tool timeout works. A client that drops the connection cancels the call |
| Response cap | **25,000 tokens** (text characters / 4). A response over the cap is cut and returned as an `isError` text |
| Content | Text blocks, `structuredContent` and `isError` pass through. Images and audio are replaced by a note |
| Destructive audit | A tool whose `readOnlyHint` is not `true` and whose `destructiveHint` is not `false` is audited (started and finished rows). If the audit row can't be written, the call is refused |
| Retries / breaker | They live in the HTTP client, so they don't apply to stdio servers |
| Names | Tool names are normalized: characters outside `[A-Za-z0-9_-]` become `_`, `__` is collapsed (it separates server and tool), and `_`/`-` are trimmed from the ends. Claude Code sees `mcp__<server>__<tool>`, at most 64 characters. A longer tool name is **cut and given a 6-character hash suffix**, not refused. A MeowHub server name is at most 12 characters, which leaves 45 characters for the tool name |
| Logs | stderr goes to a per-server log (1 MB, one rotation, lines cut at 4,000 characters after masking) with vault secrets masked |
| Secret masking in results | Every `secretEnv` value, **of any length**, is replaced by `••••` in each result's text, also in its base64 form, and as a URL, JSON or HTML may escape either. An import from Claude Code ticks only likely secrets, by name (`PASSWORD`, `TOKEN`, `KEY`…) or value (a password in a URL or connection string, a long random key); the user can change each tick (M4b D7, changed 2026-12-22). If one is put in the vault anyway, a short or common value (a user name, port or database name) therefore changes query data and SQL text in results, and can break the JSON |
| Client identity | `clientInfo.name` is always `MeowHub`, with MeowHub's version. The end client's name (Claude Code, the Playground) goes in each call's `_meta` as `meowhub/client`. Claude Code's own id of the call is passed on as it came, under `claudecode/toolUseId`, since MeowHub's commit `2d9ebc8` (2027-01-01, in no release yet). Claude Code sends that key with each call (measured on 2.1.358) |
| Protocol | MCP C# SDK 2.4.1 client. Negotiates `2026-07-28` with SDK servers |
| Coming in M12 / M10 (not built) | **M12** (was M8 until 2026-12-22): one Omni entry (`/mcp`) becomes the default. Claude Code then sees 4 meta-tools, finds tools by FTS5 search over name and description, and the 64-character limit no longer applies. Every tool also gets a `_fields` projection argument (paths such as `items[].id`), and MeowHub's cap message points to it; it can be turned off per server or tool (MC-21, which names MeowQuery). **M10:** code mode sees only read-only tools by default, and `tools/list_changed` is pushed to clients |

On this machine `dnx` is `C:\Program Files\dotnet\dnx.cmd` **[Fact]**, so a `dnx` launch goes through MeowHub's `.cmd` path above.

**FR-12.2 Requirements**

| ID | Requirement |
|---|---|
| MH-1 | **Launch.** The README has a "Use with MeowHub" section. It recommends: command = the full path to `meowquery.exe` (global tool or self-contained binary), args = `["--config", "<absolute path>"]`, and passwords as `secretEnv` referenced from the config with `${VAR}`. Do not launch with `dnx` (a `.cmd` shim) under MeowHub. Pass a DSN containing `&`, `%`, `!`, `(` or `)` through `MEOWQUERY_DSN` (secretEnv), never as an argument. Use absolute paths in args (the CWD is `%USERPROFILE%`). |
| MH-1a | **Only real secrets in `secretEnv`.** MeowHub masks every vault value inside results (FR-12.1). The MeowHub guide (`docs/meowhub.md`) says: put only passwords (and other credentials) in `secretEnv`, and make them long and random. User names, hosts, ports and database names go in the config file or in plain `env`. When importing from Claude Code, check the ticks: MeowHub pre-ticks only likely secrets, but the guess can be wrong. A DSN passed through `MEOWQUERY_DSN` puts its host and database name in the vault too, so prefer the config file with `${VAR}` for the password only. |
| MH-2 | **Discovery without a database.** `tools/list` is computed from config alone, and startup does no database I/O (FR-1.4). With the DB down, MeowHub can still import the server, and calls return `SOURCE_UNAVAILABLE`. |
| MH-3 | **Stable definitions** (FR-2.6). In MeowHub, the recommended setup is **one MeowQuery server per database**, so tool names stay bare and MeowHub's server name is the namespace. This fits a few databases. Each one is a process, and MeowHub runs at most 8 stdio servers at once, counting other servers such as `rea`. With more databases, or when several are used together, use one multi-source server with `ToolNameSuffix: "always"`. A multi-source config should always use `ToolNameSuffix: "always"`. The README lists which config changes alter tool definitions and how MeowHub classes each (FR-12.1): turning `ReadOnly` off adds the optional `analyze` (non-breaking), but the description and annotations change too, so the change is held; turning it on removes `analyze` (breaking, the tool is marked stale). |
| MH-4 | **Fast start.** The `initialize` answer comes in ≤ 1 s (§8), because an idle-stopped server restarts on the next call. |
| MH-5 | **Graceful stop** within 1 s of stdin EOF (FR-6), with the audit flushed per event (FR-11.3). |
| MH-6 | **Timeouts.** The worst case is `ConnectionTimeout + QueryTimeout` = 55 s with defaults, which is longer than MeowHub's 30 s default. The README tells MeowHub users to set a 60 s tool timeout on `execute_sql` and `explain_sql`. MeowQuery cancels the DB command when it receives `notifications/cancelled`, which MeowHub sends when its tool timeout fires (O-5). |
| MH-7 | **Response size.** MeowQuery's own cap is 80,000 characters with row-aware truncation (FR-4.4), so MeowHub's cut, which breaks JSON, never triggers. |
| MH-8 | **Result shape.** One text block, `isError` on failure, no images (FR-9.1). |
| MH-9 | **Accurate annotations** (§7): `execute_sql` on a non-read-only tool has `destructiveHint: true`, so MeowHub audits it. Read-only tools have `readOnlyHint: true`. |
| MH-10 | **Names.** Source `Id` ≤ 24 characters and matching the FR-2.2 pattern, so MeowHub neither rewrites nor cuts a tool name. The longest default name, `search_objects_<id>`, is at most 39 characters, within the 45 that a 12-character MeowHub server name leaves. |
| MH-11 | **stderr hygiene.** At `Information` level, stderr has no SQL text, no row data and no secrets, because it ends up in MeowHub's server log. SQL goes only to MeowQuery's audit file. |
| MH-12 | **Protocol.** Built on the MCP C# SDK 2.x (the same line as MeowHub's 2.4.1). Supports `2026-07-28` over stdio, and `2025-11-25` for clients that connect directly. |

**AC**
- [x] Added to MeowHub as "Local command (stdio)" with the full-path exe and `--config`, discovery lists the expected tools. After they are enabled, each works from Claude Code through MeowHub.
- [x] Discovery succeeds with the database stopped. A call then returns `SOURCE_UNAVAILABLE` with `isError: true`.
- [x] Idle stop followed by a new call, with unchanged config, shows **no** upstream changes in MeowHub's Tools tab.
- [x] MeowHub's Stop and Exit end MeowQuery by itself. The server log says "Stopped.", not "did not exit within 2 s". The audit file has every call.
- [x] With MeowHub's default 30 s timeout, a 45 s query is cancelled on the database side (`pg_stat_activity` / `sys.dm_exec_requests`). With a 60 s tool timeout, MeowQuery's own `TIMEOUT` comes back at about 40 s. (The 30 s by the MeowHub host test, the 40 s with the installed tool without MeowHub: `plan.md` M1.5 and M3.3.)
- [x] Set up as the README says (only the password in `secretEnv`), a query that returns the user name, the database name and the port comes back unmasked, and the output is valid JSON.
- [x] A source `Id` that breaks the FR-2.2 pattern (e.g. `dev.pg`, `a__b`, `_x`) fails startup with a clear message.
- [x] A large result is never cut by MeowHub's cap (no "over MeowHub's cap" notice).
- [x] A password given through MeowHub `secretEnv` appears in none of MeowQuery's audit file, MeowQuery's stderr, MeowHub's server log, or any result.
- [x] An `ntlm` source works when MeowQuery runs under MeowHub (non-elevated, in a Job Object).

---

## 7. Tool Contracts (MCP)

Descriptions are kept short to meet the token budget (G2). The final wording is set in implementation.

### 7.1 `execute_sql`
```json
{
  "name": "execute_sql",
  "description": "Execute SQL on the dev_sql (sqlserver) database.",
  "inputSchema": {
    "type": "object",
    "properties": { "sql": { "type": "string", "description": "SQL statement(s), ';'-separated" } },
    "required": ["sql"]
  },
  "annotations": { "readOnlyHint": false, "destructiveHint": true, "openWorldHint": false }
}
```
- Annotations reflect the tool's `ReadOnly` setting. Clients may use them for confirmation UX, but MeowQuery does not rely on them for enforcement.

### 7.2 `search_objects`
```json
{
  "name": "search_objects",
  "description": "Search database objects. Start with detail_level=names, then drill down.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "object_type": { "type": "string", "enum": ["schema","table","view","column","procedure","function","index"] },
      "pattern": { "type": "string", "description": "LIKE pattern, default %" },
      "schema": { "type": "string" },
      "table": { "type": "string", "description": "Requires schema; for column/index" },
      "detail_level": { "type": "string", "enum": ["names","summary","full"] },
      "limit": { "type": "integer", "minimum": 1, "maximum": 1000 }
    },
    "required": ["object_type"]
  },
  "annotations": { "readOnlyHint": true }
}
```

### 7.3 `explain_sql`
```json
{
  "name": "explain_sql",
  "description": "Show a query's execution plan. analyze=true runs it in a rolled-back transaction and returns the actual plan.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "sql": { "type": "string", "description": "Query to explain" },
      "analyze": { "type": "boolean", "description": "Actual plan (executes, then rolls back)" }
    },
    "required": ["sql"]
  },
  "annotations": { "readOnlyHint": false, "destructiveHint": false }
}
```
- On a read-only tool, `analyze` is left out of the schema, the description says "estimated plan only", and `readOnlyHint` is `true`.
- Output: `{ "success": true, "data": { "source_id": "...", "analyze": false, "format": "xml|json|text", "plan": "...", "elapsed_ms": null, "rows": null } }`.

---

## 8. Non-functional Requirements

| Category | Requirement |
|---|---|
| **Platform** | .NET 10 LTS **[D-2]**. Windows is the primary platform (the owner's machine). Linux and macOS are supported except for `ntlm`, and checked by the Linux CI job |
| **License** | MIT **[D-7]**. Dependencies must be MIT-compatible, checked in CI. The package holds their license texts (`THIRD-PARTY-NOTICES.txt`, and .NET's own notices) |
| **Distribution** | v1.0: a .NET tool package (`meowquery`), portable, installed from a local feed. Not ReadyToRun: that needs a package per platform, which installs a `.cmd` instead of the `.exe` that MeowHub needs. Later, on demand (§5.1): NuGet (`dnx MeowQuery`, `dotnet tool install -g MeowQuery`), self-contained single-file binaries (win-x64, linux-x64, osx-arm64), MCP registry `server.json` entry **[Proposal]** |
| **Startup** | ≤ 1 s from process start to the `initialize` answer. No database I/O at startup (FR-1.4). Native AOT is not a v1 goal |
| **Performance** | Tool overhead (excluding DB time) ≤ 10 ms p95 for a 1,000-row result. Rows are streamed and never materialized beyond `MaxRows + 1` |
| **Token efficiency** | 3 default tools ≤ 400 tokens per source, enforced by a CI gate. Compact row encoding |
| **Concurrency** | Concurrent tool calls are safe. Per-source pool limits. SQLite writes are serialized |
| **Statelessness** | No query results are persisted. Only audit files are written to disk |
| **Security** | No network listener. Secrets via environment variables, never logged. Dependency vulnerability scanning in CI. An SBOM is published with each public release, once there are public releases |
| **Compatibility** | SQL Server 2016+ / Azure SQL; PostgreSQL 13+; SQLite 3.35+ **[A-5]**. Classification masking (later) needs SQL Server 2019+ for `sys.sensitivity_classifications`, with the extended-property fallback on older versions |
| **Maintainability** | Connector abstraction, so a new engine needs no changes to Core. ≥ 80% line coverage in Core |
| **Docs** | README: what it is, the warning about real PII, quick start, client setup (Claude Code directly and through MeowHub; Cursor and VS Code with the team pilot). Guides in `docs/`: config reference, authentication (NTLM caveats), tools, security (the §5.3 release gate), masking and its limits, databases, MeowHub, development |

---

## 9. Architecture

### 9.1 Solution layout [Proposal]
```
MeowQuery.slnx
├─ src/
│  ├─ MeowQuery.Cli/                   # Entry point, CLI, host builder, MCP stdio wiring
│  ├─ MeowQuery.Core/                  # Config + validation, ToolRegistry, SqlClassifier,
│  │                                   # ResultFormatter, MaskingEngine, AuditLogger
│  ├─ MeowQuery.Connectors.SqlServer/  # Microsoft.Data.SqlClient; integrated + NTLM (Windows impersonation)
│  ├─ MeowQuery.Connectors.PostgreSql/ # Npgsql
│  └─ MeowQuery.Connectors.Sqlite/     # Microsoft.Data.Sqlite
├─ tests/
│  ├─ MeowQuery.Core.Tests/            # Lexer, classifier, masking, config, formatter
│  ├─ MeowQuery.Integration.Tests/     # Testcontainers (mssql, postgres) + SQLite
│  ├─ MeowQuery.Protocol.Tests/        # The built program over stdio: start, stop, stdout, audit, token budget
│  └─ corpus/                          # Read-only bypass cases as text, run by the unit and integration tests
├─ spikes/                             # Throwaway programs behind docs/spikes/, not in the solution
└─ demo/                               # demo.sql, which builds the --demo database in memory
```

### 9.2 Key abstractions
```csharp
public interface IDbConnector
{
    string Engine { get; }                       // "sqlserver" | "postgres" | "sqlite"
    ISqlDialect Dialect { get; }                 // lexer rules, quoting, read-only allow-list
    Task<ExecutionResult> ExecuteAsync(ExecutionRequest request, CancellationToken ct);   // L2 read-only, timeout, MaxRows+1, cancel
    Task<SearchResult> SearchObjectsAsync(SearchRequest request, CancellationToken ct);
    Task<ExplainResult> ExplainAsync(ExplainRequest request, CancellationToken ct);       // estimated | analyze (rolled back)
}
```
- `IConnectionFactory` per source handles auth modes. For `ntlm` it wraps the connection open in `WindowsIdentity.RunImpersonated`.
- **Core services:**
  - `SqlClassifier`: split statements and classify them for read-only.
  - `MaskingEngine`: rules, preset and strategies; `StrictMasking`, `MaskedDatabase` and `SqlReader` are strict mode's: what is masked in this database, and what a statement does with it.
  - `ToolRegistry`: builds MCP tool definitions from config.
  - `ResultFormatter`: envelope, compact rows, size caps.
  - `AuditLogger`: bounded channel plus the JSONL file sink.
- **Later:** `IClassificationProvider` per engine and `CustomToolExecutor`.
- **Custom lexer (A-7):** it serves the read-only check and strict mode's reader. ScriptDom knows only T-SQL, so PostgreSQL and SQLite would need a reader of our own anyway, and one for all three has one set of rules. It doesn't have to know all of SQL, since what it doesn't know is refused, and only where masked data is named.

### 9.3 Request flow
```
Coding agent ──stdio──► MCP server (ModelContextProtocol SDK)
  └─► ToolRegistry dispatch ─► input validation
        └─► SqlClassifier (split, read-only L1, GO check)
              └─► IDbConnector (connection/auth, read-only L2, timeout, MaxRows+1, cancel)
                    └─► MaskingEngine.apply ─► ResultFormatter (envelope, caps)
                          └─► AuditLogger.enqueue ─► response
```

---

## 10. Testing Strategy

| Level | Scope | Tooling |
|---|---|---|
| Unit | Lexer and splitter per dialect, read-only classifier, `GO` detection, masking rules, preset and strategies, config validation, interpolation, formatter | xUnit |
| Corpus | ≥ 200 read-only bypass attempts per engine against real engines. ≥ 50 masking bypasses per engine (v1.1) | Data-driven tests |
| Integration | All tools on SQL Server and PostgreSQL containers (and SQLite from M5). Timeouts, cancellation, truncation, `analyze` rollback. Locally on Docker (Kiri) on the owner's machine; in CI on the Linux runner **[Decision D-23]** | Testcontainers for .NET |
| Windows auth (M4) | `integrated` on a domain-joined machine or through the company network. `ntlm` from the owner's non-domain-joined laptop against the company SQL Server | Documented manual test; CI job later **[Proposal]** |
| Protocol | `initialize`, `tools/list`, `tools/call` over stdio; stdout purity; graceful stop on stdin EOF; `notifications/cancelled` | xUnit, SDK client |
| MeowHub | FR-12 AC. Automated: an SDK 2.4.x client test that mimics MeowHub's host (own `Process`, stdin close then 2 s grace, 30 s call timeout, definitions identical across restarts). Manual: exit check in a MeowHub Debug build on a scratch data folder | xUnit + MeowHub |
| Token budget | Token count of `tools/list` in CI; fails if > 400 | xUnit |
| Performance | Formatter, masking and audit overhead | xUnit (masking as an explicit test), results in `plan.md` |
| Client smoke | Claude Code, directly and through MeowHub. Cursor and VS Code with the team pilot | Release checklist |

---

## 11. Delivery Plan and Acceptance

### 11.1 v1.0 delivery plan (the owner, part-time, about 10–15 h a week) [Assumption A-8: estimate, not a commitment]
| Milestone | Work | Estimate | Checkpoint |
|---|---|---|---|
| **M1** | Spike on the MCP SDK and SQL Server read-only layer 2. Solution skeleton, config, CLI, MCP stdio. Lexer and read-only classifier, guardrails, formatter. SQL Server (`sql`) and PostgreSQL connectors with metadata. `execute_sql` and `search_objects`. Read-only corpus for both engines. Token gate | 5–7 weeks | **Usable through MeowHub** for the owner's own dev databases. If M1 passes 8 weeks, cut per §13.5 |
| **M2** | `explain_sql` estimated + `analyze` on SQL Server and PostgreSQL | about 2 weeks | |
| **M3** | Best-effort masking, JSONL audit, README (incl. "Use with MeowHub"), packaging as a local .NET tool, **MeowHub exit check** (FR-12 AC) | 2–3 weeks | **v1.0 release** |
| **M4** (gated, D-22) | NTLM spike (`LogonUser` + `RunImpersonated` with SqlClient from the non-domain-joined laptop), then `integrated` and `ntlm` | 1–2 weeks once the gate opens | Gate: network access **and** a database confirmed to hold no real PII |
| **M5** (optional) | SQLite connector, `--demo` | about 2 weeks | |

### 11.2 v1.0 release acceptance (after M3)
- [x] All v1.0 AC in M1–M3's scope pass locally and on the Linux CI job.
- [x] Zero successful writes in the read-only corpus.
- [x] The 3 default tools are ≤ 400 tokens.
- [x] Verified with Claude Code over stdio, directly.
- [x] Verified behind MeowHub's gateway (FR-12 AC), against the MeowHub version current at release.
- [x] Docs include the guardrail caveats and the §5.3 real-PII release gate.

### 11.3 Team pilot (later, on demand)
- Starts only if other developers want to use MeowQuery (§13.5). It then brings back what §5.1 moved out: NuGet publishing, binaries, SBOM, Cursor and VS Code checks, a Windows CI job.
- Feedback areas then: setup friction, `search_objects` usefulness, `explain_sql` for tuning, masking false positives, NTLM experience.
- Exit criteria are agreed before such a pilot starts (open item O-3). Candidate measures **[Proposal]**: number of active developers and weeks of use; queries tuned with `explain_sql`; zero unintended-write incidents; setup time per developer.

---

## 12. Roadmap

| Release | Items |
|---|---|
| **v1.0 Personal** | §5.1: M1–M3 released as 1.0.0, M4 and M5 as 1.0.2. **Done** |
| **v1.1 Governance** | §5.2: strict masking, error redaction, `GO` separator, Entra ID. **Released** (1.1.0, 2026-12-24); strict masking hardened after a security audit in **1.1.1** (2026-12-26), which had no release of its own and came with 1.2.0 |
| **1.2.0** | Preset `pii-vi`, `masked` in results, `redact-literals`, a warning of `--validate` about logins that may write (D-29). **Released** (2026-12-29) |
| **1.2.1** | `callId` in the audit log (FR-11.2) |
| **Later (on demand)** | Custom tools, DB classification, audit extensions, `health_check`, SSH tunnel, hot reload, OpenTelemetry, Docker image, NTLM on Linux/macOS, HTTP transport + auth, more engines |

---

## 13. Decisions, Assumptions, Risks and Open Items

### 13.1 Confirmed decisions (stakeholder)
| ID | Decision | Applied in |
|---|---|---|
| D-1 | Product name **MeowQuery** | Header |
| D-2 | **.NET 10 (LTS)** | §8 |
| D-3 | `explain_sql` **on by default** (query optimization is a primary workflow) | FR-2.1, FR-2.5 |
| D-4 | Default `MaxRows` = **400** | FR-4.2 |
| D-5 | Default `QueryTimeout` = **40 s** | FR-4.3 |
| D-6 | SQL Server `GO` separator in **v1.1** | FR-2.3 |
| D-7 | License **MIT** | Header, §8 |
| D-8 | Masking covers **PII only** | FR-10.1 |
| D-9 | `explain_sql` **actual plans** (`analyze`), only on non-read-only tools, always rolled back | FR-2.5 |
| D-10 | SQL Server **Entra ID** in **v1.1** | FR-1.2, §5.2 |
| D-11 | PII also detected from **DB classification metadata** (later, D-27) | FR-10.6 |
| D-12 | **Users are developers**. For v1.0 that is the owner only (D-21) | §3, §11.3 |
| D-13 | **No SQLite/database audit sink**. JSONL only | FR-11.3 |
| D-14 | SQL Server **NTLM** with explicit domain credentials in v1.0, in milestone M4 (D-22) | FR-1.6 |
| D-15 | Reasons to build: **Windows Integrated auth, PII masking + audit, extensibility in C#**. Release split into **v1.0 / v1.1 Governance**. The schedule is set by D-21 | §1.1, §5 |
| D-16 | **Local use with coding agents only: stdio, no HTTP transport or auth** | FR-6, §2.2 |
| D-17 | NTLM is **Windows-only**. No Linux/macOS/Docker NTLM | FR-1.6 |
| D-18 | v1.0 is used only on databases with **fake data, no real PII** | §3, §5.3 |
| D-19 | NTLM use case: **non-domain-joined Windows developer machines** | FR-1.6 |
| D-20 | MeowQuery must **work well behind MeowHub's MCP gateway** (`mcp-stdio`) | FR-12, FR-1.2, FR-1.4, FR-2.2, FR-2.6, FR-4.4, FR-6, FR-9.1, FR-11.2, FR-11.3 |
| D-21 | **The owner is v1.0's only user**, working part-time (about 10–15 h a week) next to MeowHub. v1.0 is built in milestones by value (M1–M5). The team pilot and public distribution move to "later, on demand" (2026-12-21) | §3, §5.1, §8, §11 |
| D-22 | **`integrated` and `ntlm` move to milestone M4**, gated: the company SQL Server can't be reached from the owner's laptop today, so NTLM can't be tested. M1 ships SQL Server with `sql` auth (2026-12-21) | §5.1, FR-1.5, FR-1.6, §11.1 |
| D-23 | **Test databases run in Docker (Kiri) on the owner's machine** through Testcontainers, and on the Linux CI runner (2026-12-21) | §10 |
| D-24 | Some of the company's databases hold real PII. **A company database is added as a source only after the owner confirms it holds none.** The databases planned for testing hold none (2026-12-21) | §3, §5.3 |
| D-25 | **The first real database is a SQL Server one** (`sql` auth), so M1.3 comes before M1.4 (2026-12-22). Which database is still open (`plan.md` Q2) | §11.1 |
| D-26 | **SQL Server may exceed the 10% masking latency limit.** The extra time, about 1.3 ms a call on a local container, is the round trip that asks where the columns come from. Matching by the result's column names alone would save it, but `SELECT email AS x` would no longer be masked (2026-12-23) | FR-10 |
| D-27 | **v1.1 is strict masking, `GO` and Entra ID.** Custom tools, database classification and the audit extensions are not important enough now and move to later (2026-12-23) | §5.2, §5.4, FR-3, FR-10.6, FR-11.4 |
| D-28 | **Strict masking may exceed the 10% masking latency limit, on all three engines.** It adds about 0.4 to 5 ms a call on local databases, most of it for asking the database whether its tables changed. Keeping that answer for a while would save it, and let a view made a moment ago show what it shouldn't. Not measured on a database across a network, where the extra round trips may weigh more (2026-12-23) | FR-10 |
| D-29 | **`redact-literals` is taken back from later (D-27) and is the default.** The audit log otherwise keeps the personal data that an agent writes in a condition. The same release brings the Vietnamese preset, `masked` in results and the login warning (2026-12-29) | FR-2.6, FR-5.4, FR-9.1, FR-10.2, FR-11.2 |

### 13.2 Assumptions
| ID | Assumption |
|---|---|
| A-3 | We use the official MCP C# SDK (`ModelContextProtocol`). The exact version is pinned at implementation time. |
| A-4 | `ConnectionTimeout` 15 s; response cap 80,000 characters (FR-4.4). |
| A-5 | Minimum engine versions: SQL Server 2016 / Azure SQL, PostgreSQL 13, SQLite 3.35. |
| A-6 | The audit `principal` is the OS user running MeowQuery. |
| A-7 | ~~A custom lexer is enough for v1.0 read-only classification. Strict masking (v1.1) may need a real parser.~~ **Settled (v1.1):** no parser was needed (§9.2). |
| A-8 | The v1.0 delivery plan (§11.1) is an estimate for the owner working 10–15 h a week, not a commitment. M1–M3 come to about 10–12 weeks. |
| A-9 | The preset pattern lists (FR-10.2) are a starting point, to be refined from use. |
| A-10 | MeowHub's behaviour in FR-12.1 is as of commit `72a99a7` (2026-12-23; v0.3.0, M8 done). The tool timeout is a per-tool setting. The 8-server limit, the 10-minute idle stop, the 2 s stop grace and the 25,000-token cap are fixed in code but may change. M12 (Omni, `_fields`) changes how Claude Code reaches MeowQuery. FR-12 is checked again against the MeowHub version current at release. |

### 13.3 Risks
| ID | Risk | Mitigation |
|---|---|---|
| R-1 | SQL Server has no session-level read-only mode, so layer 2 is weaker | Classifier is the primary defense. Corpus tests. Docs recommend read-only logins, and `--validate` warns about a login that may write |
| R-2 | v1.0 best-effort masking is easy to bypass | §5.3 release gate. Startup notice. Strict mode, the default since v1.1 |
| R-3 | `GetColumnSchema()` base-column metadata varies by provider and query shape | Name/alias fallback. Per-engine integration tests |
| R-4 | `ntlm` impersonation may interact badly with SqlClient pooling | M4 spike. Fallback: `Pooling=false` for `ntlm` sources |
| R-5 | NTLM is deprecated by Microsoft and may be blocked in some domains | Docs recommend `integrated`/Kerberos. `ntlm` is opt-in |
| R-6 | `analyze` executes real statements, and some side effects survive rollback | Non-read-only tools only. Single statement. Timeout. Audit flag. Docs warning |
| R-7 | A part-time, one-person schedule competes with MeowHub and has no slack | Milestones ordered by value, so each one is usable on its own. M1 checkpoint at 8 weeks with pre-agreed cuts (§13.5) |
| R-8 | Token budget creep | CI token gate |
| R-9 | Under MeowHub, most changes to a tool definition (name, description, annotations, schema text, a removed parameter) are held for approval or create disabled tools, which adds friction after config changes. Only a new optional parameter applies by itself | Stable definitions (FR-2.6), one source per server or `ToolNameSuffix: "always"`, docs explaining which config changes alter definitions and how MeowHub classes them (MH-3) |
| R-10 | MeowHub's 30 s default tool timeout is shorter than MeowQuery's 40 s query timeout, so a long query ends with MeowHub's generic timeout | README setup step (60 s tool timeout). Cancellation propagated to the database (O-5) |
| R-11 | MeowHub masks every `secretEnv` value inside results. A short or common value silently changes query data, and can break the JSON | MH-1a guidance in `docs/meowhub.md` (only long, random passwords in `secretEnv`) and its AC. **Lower since MeowHub `8d34489` (2026-12-22):** only likely secrets are ticked on import. What is in the vault is still masked at any length |
| R-12 | MeowHub runs at most 8 stdio servers at once. With one MeowQuery per database, calls can fail with "8 local servers are busy already" | MH-3: one multi-source server when there are many databases |
| R-13 | A company database with real PII is added by mistake, and its data goes into the agent's context | D-24: confirm before adding. `ReadOnly` on company sources. When in doubt, treat it as holding PII |
| R-14 | Strict masking has a hole nobody has found, or refuses SQL that is harmless | What isn't known is refused; corpus, fuzz tests; database permissions behind it (§5.3). `best-effort`, `Exclude` and rules per table are the ways out |

### 13.4 Open items (non-blocking for v1.0)
| ID | Item | Needed by |
|---|---|---|
| O-1 | Should `analyze` be allowed for `SELECT`-only statements on read-only tools (e.g. a read replica)? Currently not allowed (D-9) | On demand |
| O-2 | Which PostgreSQL label provider do teams use, if any (`anon`, `sepgsql`, none)? This sets the FR-10.6 defaults | FR-10.6 |
| O-3 | Team pilot exit criteria and success targets (§11.3), if a team pilot happens. Owner: product owner | Before such a pilot |
| O-4 | ~~Which engines come first~~ **Closed (2026-12-21):** SQL Server first (the company's, through NTLM, in M4; `sql` auth on dev databases in M1), then PostgreSQL. SQLite is optional (M5) | — |
| O-5 | Does MeowHub's SDK client send `notifications/cancelled` when its tool timeout fires? **Yes [Fact]:** since `fac3957`, a MeowHub test shows a timed-out call is cancelled at the server. MeowQuery then stops the query in the database (the MeowHub host test, `plan.md` M1.5) | Closed |
| O-6 | Should MeowHub forward the end client's name (e.g. in `_meta`) so that MeowQuery's audit can record it? **Closed (2026-12-22):** MeowHub sends it in `_meta` as `meowhub/client` since `fac3957`; the audit records it as `endClient` (FR-11.2) | Closed |
| O-7 | MeowHub M12 (was M8) adds a `_fields` projection argument (paths such as `items[].id`) to every tool, and its cap message points to it. MeowQuery's compact rows (`columns` + arrays) cannot be projected by column name, so `_fields` only costs schema tokens here. **Answered:** MeowHub will let projection be turned off per server or tool, and its cap message then says to narrow the query (its MC-21, planned). Re-check FR-12 when M12 ships | MeowHub M12 |

### 13.5 Decision triggers (when to revisit)
- **Someone wants to use MeowQuery against real PII:** §5.3 says what it needs.
- **A shared or remote server is requested:** re-open D-16 (HTTP + auth).
- **An NTLM need appears on Linux, macOS or Docker:** re-open D-17 with a GSSAPI / `gss-ntlmssp` spike.
- **M1 is not done after 8 weeks:** cut in this order:
  1. PostgreSQL in M1 (SQL Server alone is the first need; PostgreSQL moves to after M3).
  2. PostgreSQL `analyze` in M2.
  3. The `pii` preset in M3 (keep explicit rules).
- **M4's gate opens** (the company SQL Server is reachable with an AD account, and the target database holds no real PII): run the NTLM spike next, ahead of M5.
- **The M4 NTLM spike fails:** ship `integrated` only, and move `ntlm` to v1.1.
- **Another developer wants to use MeowQuery:** bring back the team pilot (§11.3) and what §5.1 moved out of v1.0 (NuGet, binaries, SBOM, Cursor and VS Code, Windows CI).

---

## 14. References

- DBHub: https://github.com/bytebase/dbhub. Docs: https://dbhub.ai (tools `execute_sql`, `search_objects`, custom tools; TOML config; CLI).
- MCP Toolbox for Databases: https://github.com/googleapis/mcp-toolbox. Docs: https://mcp-toolbox.dev (configuration; sources `postgres`, `mssql`, `sqlite`; tools; authentication; telemetry).
- Model Context Protocol: https://modelcontextprotocol.io
- MCP C# SDK: https://github.com/modelcontextprotocol/csharp-sdk
- MeowHub (local repo `D:\Repository\MeowHub`, commit `72a99a7`, first checked at `036e01b`): `docs/design/mcp-gateway.md`, `docs/product/mcp.md`, `docs/product/milestones.md`, `docs/plan/M4b.md`, `docs/spikes/m4b-stdio.md`, `src/MeowHub.Mcp/Runtime/ToolPipeline.cs`, `StdioProcessHost.cs`, `StdioCommand.cs`, `SecretMasker.cs`, `GatewayOptions.cs`, `src/MeowHub.Mcp/Registry/Names.cs`, `Diffs.cs`, `src/MeowHub.Mcp/Connectors/Stdio/StdioConnector.cs`

> Research note: the DBHub and MCP Toolbox facts above come from their public README and documentation as read on 2026-12-21. They were not verified against source code. Items there marked as unverified were deliberately not relied on.
