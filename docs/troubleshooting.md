# Troubleshooting and FAQ

_Step 12 of 12 in the [reading order](README.md#reading-order)._

Fixes for the errors people hit first, and answers to common questions.

## Errors

### `The vault refused the database credentials read at database/static-creds/app: HTTP 403 (permission denied …)`

The token's policy lacks `read` on that path, or the path is wrong. Check `Mount`, `Role` and `RoleKind`: a static role
is read at `static-creds/`, a dynamic one at `creds/`.

### `The vault holds no KV v2 secret at …` or `The KV v2 secret at … has no text value under the … key`

The `KeyValue` read found no secret: the path is wrong, the latest version was deleted or destroyed, or the mount is
KV version 1. `Mount` is the KV mount and `Role` the path inside it, without `data/`. When the secret is there, check
the key names: `KeyValuePasswordKey` (default `password`) and `KeyValueUsernameKey` (default `username`), or set
`KeyValueUsername` when the secret holds only the password. The values must be strings. A 403 at `…/data/…` means the
policy lacks `read` on the data path. See [Use a key-value secret](flows/key-value-secret.md).

### `The vault refused the database credentials read …: HTTP 400: unknown role: …`

The role does not exist on that mount, or `RoleKind` names the wrong kind.

### `The vault refused the … HTTP 503 (sealed or in standby)`

The vault is sealed or the node is a standby without request forwarding. The held login keeps being served until it
expires.

### `NpgsqlDataSource is registered for static roles and key-value secrets only`

A dynamic role's user name changes with every lease. Inject `DbDataSource` or `VaultNpgsqlDataSource`, and pass the
latter to EF Core's `UseNpgsql`, or use the EF Core interceptor.

### A rejected login (`28P01`, `18456`, `1045`, `ORA-01017`) reaches my code

Through a package data source or the EF Core interceptor this means the fresh login was rejected too: the vault's
stored password differs from the database's (someone changed it in the database directly). Rotate it through the vault
(`vault write -f database/rotate-role/<role>`). Through a driver's own data source (`UseVaultCredentials` on a builder)
one failed open per rejection is expected; the next open uses a fresh login.

### A rejected login is not retried with a driver that has no package

The generic test looks for SQLSTATE `28000` or `28P01`. Drivers that set none (MySql.Data, for one) need their own
`IsAuthenticationFailure` in `DbDriverHooks`; see [Choose a provider](flows/choose-a-provider.md).

### `The keyword 'user id' is not supported` or a similar connection string error

The driver names the user name or password key differently. Set `UsernameKey` and `PasswordKey` in `DbDriverHooks`.

### Two data sources share a role

Give each its own `VaultDatabaseCredentialProvider`, or share one provider: a provider serves one role, and any number
of data sources and EF Core contexts can use it.

### MongoDB: `ObjectDisposedException` from a `MongoClient`

The code kept a client read from `VaultMongoClient.Current` (or an `IMongoDatabase` or EF Core context built on one)
past a login change plus `RetiredClientDrainTime`, and the holder disposed it. Read `Current` (or resolve
`IMongoDatabase`, or create the context) per operation or unit of work, and keep the drain time longer than your
longest operation, cursor or session.

### MongoDB: `Command … requires authentication` or `MongoAuthenticationException` reaches my code

The operation ran on a snapshot client (not through `ExecuteAsync`) after the login was rotated or revoked. The holder
has marked the login rejected; the next read of `Current` gets a fresh one. Run the operation through `ExecuteAsync` to
have it retried. If it keeps happening through `ExecuteAsync`, check that `AuthSource` matches the `db` of the role's
`creation_statements` (`admin` by default).

### MongoDB EF Core: `ManyServiceProvidersCreatedWarning`, or `changed an option that must be constant`

The first comes from `UseMongoDB(client, …)` with a new client per context; use `UseVaultMongoDB`, which shares one
internal service provider per `VaultMongoClient`. The second means two contexts on the same `VaultMongoClient` set
different values for an option EF Core keeps per internal service provider (`EnableSensitiveDataLogging`,
`EnableDetailedErrors`): make them agree, or give one of them its own internal provider with
`UseInternalServiceProvider`.

### Revocation warnings after a dynamic login is replaced

Add `update` on `sys/leases/revoke` to the policy, or set `RevokeRetiredLeases = false` to let the vault drop old
logins at their max TTL.

## Questions

### Does it work with OpenBao and HashiCorp Vault?

Yes. The test suite runs PostgreSQL 17 and MySQL 8.4 against both in dev mode. SQL Server 2022 runs against HashiCorp
Vault, because OpenBao ships no SQL Server plugin. Oracle's plugin ships in neither image (it needs Oracle Instant
Client), so the Oracle tests run against a real Oracle database with the vault's HTTP API simulated in process. MongoDB
8 runs against HashiCorp Vault only: OpenBao ships no MongoDB plugin.

### Is there a SQLite package?

No. SQLite has no logins, so there is nothing for a vault to issue or rotate.

### Why does Npgsql not use `UsePeriodicPasswordProvider`?

Npgsql's periodic provider refreshes on a fixed interval and cannot be told to refresh now. The package uses
`UsePasswordProvider`, which Npgsql calls at each physical open, and serves it from its own cache, so it can refresh at
the vault's TTL and at once after a rejected password. MySqlConnector's builder only offers a periodic provider, so
`UseVaultCredentials` on `MySqlDataSourceBuilder` uses it with a short interval; `VaultMySqlDataSource` uses the
per-connection password callback instead.

### Does every connection call the vault?

No. Every open asks the provider, which answers from its cache until the refresh time. The vault is called once per
refresh, shared by all concurrent callers.

### How do I trust a private CA?

Pass an `HttpClient` built on your own `SocketsHttpHandler` (with `SslOptions.RemoteCertificateValidationCallback` or a
custom trust store) to `VaultDatabaseCredentialProvider`. With dependency injection, register your own
`VaultDatabaseCredentialProvider` singleton before calling an `Add…DataSource` method; the packages keep yours.

### Can I use Vault Agent?

Yes: point `TokenFile` at the agent's sink. The file is read again at every sign-in.

---

<!-- nav -->
- Previous: [API reference](reference.md)
- [Documentation home](README.md)
