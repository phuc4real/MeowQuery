# Spike S5: NTLM with explicit domain credentials

> Plan: `plan.md` M4. Date: 2026-12-23. Windows 11, not domain-joined. `Microsoft.Data.SqlClient` 7.0.1.
> Code: `spikes/S5.Ntlm`. Question: do `LogonUser(NEW_CREDENTIALS)` and `RunImpersonated` give SqlClient the right account, also through `async` and the pool (R-4)?
> Part 1 ran against a made-up server that speaks enough TDS to read the `DOMAIN\user` in the client's last NTLM message. It checks no password. Part 2 ran against a real domain.

## Part 1: made-up server

| Case | Result |
|---|---|
| `LogonUser` with an account that doesn't exist | Succeeds. The token has the **process's own** name and SID; the account shows only towards the network |
| `Open` and `OpenAsync` inside `RunImpersonated` | The right `DOMAIN\user`. No impersonation is left after the `await` |
| Two tokens, **the same** connection string, pooled | **The second account gets the first one's connection.** The pool key is the connection string and the Windows SID, which are equal |
| A token, then no impersonation, the same connection string | The same mistake |
| A connection string per source, 40 opens at once, pools of 3 | Always the right account, 3 logins each |

## Decisions

1. **Go.** Pooling stays on, with the source's `Id` in `Application Name`, so that no two sources have the same connection string.
2. `ConnectRetryCount=0`: a reconnect inside a command would run outside the impersonation.
3. A wrong password shows only when a connection opens, and counts towards the domain's lockout. MeowQuery tries once, then not for 5 minutes.

## Part 2: a real domain

`s5 <host> <database> <DOMAIN\user>`, run by the owner from the laptop outside the domain, against a company SQL Server 2022 (16.0.4335.5). It asks for the password and only reads who it is.

| Check | Result |
|---|---|
| `SUSER_SNAME()` | The given `DOMAIN\user` |
| `auth_scheme` | NTLM |
| First connection, encrypted | 1.7 s |
| 12 at once on a pool of 3 | All the same account, 2.2 s |
| `trustServerCertificate=false` | Refused: the server's certificate comes from an authority this laptop doesn't trust. It failed before the login, so it doesn't count towards the lockout |

Not tried on the real domain: a wrong password (it counts towards the lockout), and two accounts at once.
