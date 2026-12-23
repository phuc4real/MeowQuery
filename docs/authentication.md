# Authentication for SQL Server

[← README](../README.md)

The default is `sql`: a user and a password. The others are set with `Authentication`, or `authentication=` in a DSN. PostgreSQL takes a user and a password, and SQLite has no logins.

| `Authentication` | Logs in as | `User` | `Password` |
|---|---|---|---|
| `sql` | a SQL Server login | its name | its password |
| `integrated` | the Windows user that runs MeowQuery | – | – |
| `ntlm` | a domain account, from a Windows machine outside the domain | its name, with `Domain` | its password |
| `entra-default` | whoever is signed in on this machine: `az login`, Visual Studio, environment variables, a managed identity | – | – |
| `entra-managed-identity` | the machine's managed identity | the client id of a user-assigned one, or nothing | – |
| `entra-service-principal` | an application | its client id | its secret |

## Windows: `integrated`

```
sqlserver://host/database?authentication=integrated
```

Prefer it on a machine in the domain: it can use Kerberos.

On Linux it needs a Kerberos ticket (`kinit`), and the server's full name as the host. The audit log names the system's user there, not the ticket's.

## Windows: `ntlm`

Connects as `runas /netonly` does. Windows only.

```json
{ "Id": "dev", "Type": "sqlserver", "Host": "sql01.corp.example", "Database": "app", "Authentication": "ntlm", "Domain": "CORP", "User": "jdoe", "Password": "${AD_PASSWORD}" }
```

- NTLM is an old protocol that Microsoft is phasing out, and some domains block it. Leave `Encrypt` on.
- **A wrong password counts towards the domain's lockout.** After a refused login MeowQuery doesn't try that source again for 5 minutes; a restart does.
- `AD_PASSWORD` is the password of a person's account. Keep it in MeowHub's vault rather than in a client's config, which is plain text.

## Entra ID

For SQL Server and Azure SQL. After `az login`:

```
sqlserver://myserver.database.windows.net/app?authentication=entra-default
```

- MeowQuery never opens a browser itself, since an agent that tries again would open one more.
- `Encrypt` must stay on.
- These modes are tested against a made-up server and token service, **not yet against a real Azure database**.
