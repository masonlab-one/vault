# Troubleshooting and FAQ

_Step 16 of 16 in the [reading order](README.md#reading-order)._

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
expires; to keep it past that, see [Ride out a vault outage](#ride-out-a-vault-outage).

### Ride out a vault outage

By default a login is not served past its end: a dynamic lease's expiry, or a static role's next rotation. When the
vault is down longer than that, opens fail with `VaultCredentialException`. Set `ServeHeldLoginWhileVaultUnavailable`
to keep using the held login instead:

```csharp
builder.Services.AddVaultDatabaseCredentials(options =>
{
    // ...
    options.ServeHeldLoginWhileVaultUnavailable = true;
});
```

- It covers a vault that does not answer (a failed connection or a timeout) and a 5xx answer, such as 503 when sealed.
  A refusal (403 for a revoked token or role, any other 4xx) still fails as before.
- A dynamic user outlives its lease only because the vault is not there to drop it; a static role's password is not
  rotated while the vault is down. When the database rejects the held login (`28P01`, `WRONGPASS`, `ACCESS_REFUSED`
  and the rest), it is dropped as usual and the next read waits for the vault.
- The vault is tried again every `FailureRetryDelay`; reads do not wait for it. The first login it serves replaces the
  held one (event 21).
- One warning when the outage starts (event 19), debug lines while it lasts (event 20).
- The login is kept in memory only: a process that starts during an outage has none to serve.
- `KeyValue` roles need no option: their password never expires.
- Static roles: the held password is already used until the next rotation plus `RotationGrace` without the option,
  so the option matters only past a rotation the vault could not make. One window stays open: if the vault goes down
  in the 1 to 2 seconds between a rotation and the app reading the new password, the held password is the old one.
  The database refuses it, the provider stops serving it (event 22), and new opens fail until the vault is
  back. Open connections keep working.

`VaultDatabaseCredentialProvider.VaultUnavailableSince` is set while the held login is being served this way. A health
check can report it (needs `Microsoft.Extensions.Diagnostics.HealthChecks`):

```csharp
public sealed class VaultLoginHealthCheck(VaultDatabaseCredentialProvider provider) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(provider.VaultUnavailableSince is { } since
            ? HealthCheckResult.Degraded($"The vault cannot be reached since {since:O}; serving the held login.")
            : HealthCheckResult.Healthy());
}

builder.Services.AddHealthChecks().AddCheck<VaultLoginHealthCheck>("vault-login");
```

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

### RabbitMQ: `AlreadyClosedException` with `320 CONNECTION_FORCED - user '…' is deleted`

The vault deleted the connection's user: its lease was revoked, or it ended because nothing renewed it. RabbitMQ
closes a deleted user's connections at once. The holder has marked the login rejected, and the next
`GetConnectionAsync` opens a connection with a fresh user; run the work through `ExecuteAsync` to have it retried. If
it happens at every max TTL, `RetiredConnectionDrainTime` is longer than the time a re-issued lease has left: shorten
it, or raise the max TTL. With `VaultRabbitMQCredentialsProvider` on its own, it is expected once per max TTL;
automatic recovery reconnects.

### RabbitMQ: `ACCESS_REFUSED - Login was refused using authentication mechanism PLAIN`

The user is gone or never existed on this broker. The holder reads a fresh user and opens once more; when that is
refused too, check that the engine's `config/connection` points at the broker the app connects to (a cluster shares
its users, separate brokers do not). In automatic recovery, call `Watch(connection)` on the credentials provider, or
recovery keeps retrying the dead user.

### RabbitMQ: `Feature transient_nonexcl_queues is deprecated`

Not this package: RabbitMQ 4 refuses non-durable queues that are not exclusive. Declare shared queues durable (or as
quorum queues), and per-connection queues exclusive.

### Redis: commands time out with `No connection is available` and `AuthenticationFailure`

The multiplexer cannot reconnect. StackExchange.Redis keeps naming its first authentication failure in these errors,
so the cause may be a rejected login or Redis being unreachable. The holder tells them apart by signing in on a second
multiplexer after `RejectedLoginCheckDelay`; its Debug log `Checking the Redis login … failed` says why that sign-in
failed when it was not a rejection. If the vault keeps serving a login Redis rejects, check that the role's
`username` (static) or `creation_statements` (dynamic) match the ACL users Redis has, and that the vault's own Redis
user may run `ACL SETUSER` and `ACL DELUSER`.

### Redis: `NOPERM` errors

A missing ACL permission is not a rejected login and is never retried. Add the command, key pattern (`~…`) or channel
pattern (`&…`) to the role's `creation_statements`; since Redis 7 a new user has no channel access unless granted. See
[Use Redis](flows/redis.md#vault-set-up).

### Redis: `Redis Sentinel configurations (serviceName) are not supported`

StackExchange.Redis connects to Sentinel through a copy of the configuration, which the holder cannot write the login
into. Connect to the primary's endpoints instead.

### Revocation warnings after a dynamic login is replaced

Add `update` on `sys/leases/revoke` to the policy, or set `RevokeRetiredLeases = false` to let the vault drop old
logins at their max TTL.

## Questions

### Does it work with OpenBao and HashiCorp Vault?

Yes. The test suite runs PostgreSQL 17 and 19 and MySQL 8.4 and 9.7 against both in dev mode. SQL Server 2022 and 2025
run against HashiCorp Vault, because OpenBao ships no SQL Server plugin. Oracle's plugin ships in neither image (it
needs Oracle Instant Client), so the Oracle tests run against a real Oracle database with the vault's HTTP API simulated
in process. MongoDB 8 and 9 run against HashiCorp Vault only: OpenBao ships no MongoDB plugin. RabbitMQ 4 runs against
both: each ships the RabbitMQ secrets engine. Redis 8 runs against both.

### Why is the RabbitMQ package not called `MasonLab.Vault.Database.RabbitMQ`?

RabbitMQ is not a database, and its users come from the vault's RabbitMQ secrets engine, not the database secrets
engine. The package still depends on `MasonLab.Vault.Database`, the core shared by all the packages, for sign-in, leases
and retirement, and ships with the same version.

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
