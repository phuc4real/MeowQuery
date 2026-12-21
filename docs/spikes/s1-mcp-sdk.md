# Spike S1: MCP C# SDK 2.4.1 as MeowQuery's server

> Plan: `plan.md` M1.0, S1. Date: 2026-12-21. Machine: Windows 11, .NET SDK 10.0.405, `ModelContextProtocol` 2.4.1, `Microsoft.Extensions.Hosting` 10.0.16.
> Code: `spikes/S1.McpServer` (a server shaped like MeowQuery's host) and `spikes/S1.Probe` (hosts it as MeowHub does: its own `Process`, `StreamClientTransport`, `ClientInfo` "MeowHub"). Run: `dotnet run --project spikes/S1.Probe -c Release -- <path to s1-server.exe> [--eof-stop]`.

## Results

| # | Question | Result |
|---|---|---|
| A | Time from process start to the `initialize` answer | JIT build: median **~310 ms** (7 runs, 294–339 ms). ReadyToRun (`win-x64`, framework-dependent): median **~220–250 ms**; one cold run at 1,006 ms. Both under the 1 s target (§8). |
| A | Negotiated protocol with an SDK 2.4.1 client | `2026-07-28`. The client also calls `server/discover` (new in that version); the SDK answers it. |
| B | Custom `WithListToolsHandler`: are names, order, schemas and annotations listed as built? | **Yes**, byte-identical across two starts. Only differences from the built JSON: `'` is escaped as `\u0027` (same meaning), and annotation keys come out in alphabetical order. Neither changes MeowHub's diff, which compares JSON values. |
| C | Does `notifications/cancelled` reach the handler's token? | **Yes.** The client cancelled after 1,000 ms; the handler's `Task.Delay` saw it at 984 ms. |
| F | A `2025-11-25` client | The server answers with `protocolVersion: 2025-11-25`. |
| F | stdout purity | Every stdout line was JSON-RPC (3 of 3). An unknown tool name reaches the custom call handler (it answered with `isError: true` as written), not a JSON-RPC error. |
| G | A config error | Exit code 2, **0 characters on stdout**, the reason on stderr. |
| I | stdin closed while idle | Exits by itself with code 0 in **25 ms**. |
| D | MeowHub's stop (client disposed, then stdin closed) with a 30 s call running, **default `WithStdioServerTransport`** | **Fails FR-6.** The transport logs "completed reading messages", but the call keeps running (its token is not cancelled) and the process doesn't exit. It would be killed after MeowHub's 2 s grace, and the journal never got `stopped`. |
| E | Only stdin closed, same call | Same failure. |
| D, E | The same with **`--eof-stop`** (below) | Exits by itself with code 0 in **37–38 ms**. The running call is cancelled (`call.cancelled after 482 ms`), and the journal gets `stopping` and `stopped` before exit. |

## The fix (`--eof-stop`), to use in MeowQuery

The SDK's session doesn't cancel in-flight handlers when its input ends; it waits for them. MeowQuery does it itself:

1. stdin is read through a small wrapper stream that calls back once when a read returns 0 bytes (end of input). It is given to `WithStreamServerTransport(stdin, stdout)` instead of `WithStdioServerTransport()`.
2. The callback cancels an app-wide **stop token** and calls `IHostApplicationLifetime.StopApplication()`.
3. Every tool call runs on a token linked to the call's own token (MCP cancellation) **and** the stop token. Cancelling it cancels the `DbCommand` (FR-6).
4. `ApplicationStopping` also cancels the stop token, so Ctrl+C and SIGTERM take the same path.
5. `HostOptions.ShutdownTimeout` = 1 s.

## Also found

- **The SDK logs a stack trace on stderr** for a handler that ends with `OperationCanceledException` during a stop. MeowQuery's call handler catches cancellation itself and returns a result (`TIMEOUT`, or a "stopped" error), so stderr stays clean (MH-11).
- **SDK logs at `Information`** include every request's method and timing ("method 'tools/call' request handler completed in …"). MeowHub's code notes that the SDK writes whole messages at `Trace`, which for MeowQuery would mean SQL text and results on stderr. So MeowQuery sets the `ModelContextProtocol` log category to `Warning`, whatever `--log-level` says (MH-11).
- **Not run:** Ctrl+C and SIGTERM (sending them to a child process on Windows needs more harness than this spike). They go through `ApplicationStopping`, which item 4 above covers. Checked by hand in M1.1 from a terminal.

## Decisions

- **D2 confirmed:** custom `tools/list` and `tools/call` handlers on SDK 2.4.1.
- **New for M1.1:** the EOF stop above (wrapper stream, stop token linked into every call, `ApplicationStopping` → stop token, 1 s shutdown timeout); the `ModelContextProtocol` log category at `Warning`; cancellation caught in the call handler.
- **Startup:** ReadyToRun for the packaged tool (D10). The JIT build is already within target, so ReadyToRun is a margin, not a must.
