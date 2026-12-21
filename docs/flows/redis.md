# Use Redis

_Step 7 of 15 in the [reading order](../README.md#reading-order)._

`MasonLab.Vault.Redis` gives StackExchange.Redis rotating Redis ACL logins from the vault's `redis-database-plugin`, for
static and dynamic roles. HashiCorp Vault and OpenBao both ship the plugin.

## Why one multiplexer for life

StackExchange.Redis reads the user name and password from the `ConfigurationOptions` a multiplexer was opened with at
every handshake, and since 3.5 can sign open connections in again with `ReauthenticateAsync` (the hook Entra ID token
refresh on Azure uses). So unlike the MongoDB and RabbitMQ holders, `VaultRedisConnection` never builds a second
multiplexer:

- The multiplexer is connected at the first use, with the vault's login written into the holder's own copy of your
  configuration.
- When the vault serves a new login, it is written into that configuration, so every later reconnect signs in with it.
- **Static role** (a rotated password): nothing else is needed. Redis keeps a connection that already signed in working
  after its user's password changes; only a reconnect needs the new password.
- **Dynamic role** (a new user per lease): the open connections are signed in again as the new user (`AUTH`). A RESP2
  subscription connection with active subscriptions cannot run `AUTH`, so it is reconnected and resubscribed at once
  (messages published during that reconnect are lost, as with any pub/sub reconnect). After `RetiredLoginDrainTime`
  (default 30 seconds) the old lease is revoked, the vault deletes the old user, and Redis closes any connection still
  signed in as it; that connection reconnects as the new user.

Because the instance never changes, `IConnectionMultiplexer` can be injected and kept like any other singleton, and
handed to libraries that take one: the ASP.NET Core Redis cache, Data Protection, SignalR's Redis backplane.

## Set up

```csharp
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Redis;

builder.Services.AddVaultRedis(
    "redis.internal:6379,ssl=true", // no user name or password: they come from the vault
    options =>
    {
        options.Address = new Uri("https://vault.internal:8200");
        options.Role = "orders-cache";
        options.RoleKind = VaultRoleKind.Dynamic;      // or Static (the default)
        options.AuthMethod = VaultAuthMethod.Kubernetes;
        options.KubernetesRole = "orders";
    },
    redis => redis.RetiredLoginDrainTime = TimeSpan.FromMinutes(1));

// Inject IConnectionMultiplexer, or VaultRedisConnection for ExecuteAsync.
```

This registers, as singletons, a `VaultRedisConnection` over a `VaultDatabaseCredentialProvider` of its own, and the
`IConnectionMultiplexer` it holds, connected at its first resolution. The vault options are the named
`VaultDatabaseOptions` instance `VaultRedis` (`VaultRedisConnection.OptionsName`), so a database login registered with
another package and a Redis user can come from different roles side by side:

```csharp
builder.Services.Configure<VaultDatabaseOptions>(VaultRedisConnection.OptionsName, builder.Configuration.GetSection("VaultRedis"));
builder.Services.AddVaultRedis(builder.Configuration.GetConnectionString("cache")!);
```

The container's disposal closes the multiplexer and, for a dynamic role, revokes the lease, so the vault deletes the
user.

### The ASP.NET Core Redis cache

`Microsoft.Extensions.Caching.StackExchangeRedis` takes the multiplexer through `ConnectionMultiplexerFactory`:

```csharp
builder.Services.AddStackExchangeRedisCache(_ => { });
builder.Services.AddOptions<RedisCacheOptions>().Configure<VaultRedisConnection>((options, redis) =>
    options.ConnectionMultiplexerFactory = async () => await redis.GetMultiplexerAsync());
```

The cache closes the multiplexer when the cache itself is disposed, at shutdown; leave its `UseForceReconnect` switch
off (the default), which would close the shared multiplexer on a connection error.

### Without dependency injection

```csharp
using var provider = new VaultDatabaseCredentialProvider(vaultOptions);
await using var holder = VaultRedisConnection.Create("redis.internal:6379", provider, null, logger);
var redis = await holder.GetMultiplexerAsync(cancellationToken);
```

`Create` also takes a `ConfigurationOptions` built in code; it is copied, so your instance is never changed.
`VaultRedisConnectionOptions.ConfigureOptions` sets the holder's copy up further (TLS, timeouts, client name, retry
policy). A user name or password in either is replaced by the vault's login.

## Use the multiplexer

| Member | What it does |
| --- | --- |
| `GetMultiplexerAsync()` | The multiplexer, connected at the first call. Later calls return the same instance and hand it the vault's login of the moment. |
| `GetMultiplexer()` | The same, blocking while the vault is asked or the first connect runs. |
| `ExecuteAsync(operation, cancellationToken)` | Runs the operation and, when it failed with a rejected login or a closed connection (Redis closes a deleted user's connections) and a check confirms the login was rejected and a fresh one was read, runs it once more. |
| `IsAuthenticationFailure(exception)` | True for a `RedisConnectionException` with `AuthenticationFailure`, or a `RedisServerException` of kind `NoAuth` or `WrongPass`. |

`ExecuteAsync` may run the delegate twice: keep it to steps that are safe to repeat. Commands sent through the
multiplexer directly are not retried, but StackExchange.Redis queues them while it reconnects (its backlog), so most
reach Redis once the fresh login is in place.

## When Redis rejects the login

A reconnect can meet a login Redis no longer accepts: the vault rotated a static password before the holder read it
again (the holder caches it until a little after the vault's next rotation), the password was changed by hand, or a
dynamic user was deleted (its lease revoked or expired). Redis answers `WRONGPASS`, and the multiplexer keeps
reconnecting with the same login.

StackExchange.Redis raises `ConnectionFailed` only once per outage, and keeps reporting a multiplexer's first
authentication failure in later errors, so neither tells a rejected login from a network failure. The holder asks
Redis directly instead:

```mermaid
sequenceDiagram
    autonumber
    participant M as Multiplexer
    participant H as VaultRedisConnection
    participant P as Probe multiplexer
    participant Provider as VaultDatabaseCredentialProvider
    participant Bao as Vault
    participant R as Redis

    R--xM: connection closed (user deleted, network, restart)
    M->>H: ConnectionFailed
    M->>R: reconnect: AUTH user password
    R-->>M: WRONGPASS
    Note over H: RejectedLoginCheckDelay later, still disconnected
    H->>P: connect with the same login
    P->>R: AUTH user password
    R-->>P: WRONGPASS
    P-->>H: RedisConnectionException (AuthenticationFailure)
    H->>Provider: invalidate, read again
    Provider->>Bao: static-creds or creds
    Bao-->>Provider: fresh login
    H->>M: write the login into the configuration
    M->>R: next reconnect: AUTH with the fresh login
    R-->>M: OK
```

1. The multiplexer reports a failed connection.
2. After `RejectedLoginCheckDelay` (default 2 seconds), if it is still disconnected, the holder opens a short-lived
   second multiplexer with the same login. A fresh multiplexer reports exactly why it could not connect.
3. If Redis rejects that login, the provider's login is invalidated and read again, and the fresh login is written into
   the held multiplexer's configuration. Its own reconnect, on StackExchange.Redis's retry policy, then signs in.
4. If the probe signs in, or cannot reach Redis at all, nothing is read from the vault.
5. While the multiplexer stays disconnected the check repeats, at doubling intervals up to a minute.

A failed first connect (with `abortConnect=true`, the default outside Azure) is retried once with a fresh login when
Redis rejected the first one, like every other package's open. As on every path, a login read after a rejection is kept
for `InvalidationGap` (default 5 s), so a vault that keeps serving a wrong password costs one read per gap.

## Options

`VaultRedisConnectionOptions`, passed to `VaultRedisConnection.Create` or set through `AddVaultRedis`'s
`configureConnection`.

| Option | Default | Meaning |
| --- | --- | --- |
| `RetiredLoginDrainTime` | 30 seconds | Dynamic roles: how long a replaced user's lease is kept after the connections moved to the new user, before it is revoked. Keep it shorter than the time a re-issued lease has left. |
| `KeepLoginFresh` | true | Read the login again at each refresh time in the background (the core's `VaultLeaseKeeper`), so a dynamic lease is renewed and a new user signed in even when the app does not ask for the multiplexer. A failed read is logged as event 18 and tried again after `FailureRetryDelay`. |
| `RejectedLoginCheckDelay` | 2 seconds | How long the multiplexer must stay disconnected after a failure before its login is checked. |
| `ConfigureOptions` | none | Further set-up of the holder's copy of the StackExchange.Redis configuration. |

## Vault set-up

Redis 6 or later with ACLs. The vault signs in as a user of its own that may manage the others:

```sh
redis-cli ACL SETUSER vault on '>…' '~*' '&*' '+@all'   # or a narrower set that includes +acl

vault secrets enable database
vault write database/config/cache \
    plugin_name=redis-database-plugin \
    host="redis.internal" port=6379 tls=true ca_cert=@ca.pem \
    username="vault" password="…" allowed_roles="orders-cache,orders-static"

# Dynamic: an ACL user per lease, with these rules.
vault write database/roles/orders-cache db_name=cache default_ttl=1h max_ttl=24h \
    creation_statements='["~orders:*", "&orders:*", "+@read", "+@write", "+@pubsub", "+ping", "+echo", "+client|setname", "+client|setinfo", "+hello", "+info", "+cluster|nodes", "+config|get"]'

# Static: an existing ACL user whose password the vault rotates.
vault write database/static-roles/orders-static db_name=cache username="orders_app" rotation_period=24h
```

The rules are standard [ACL rules](https://redis.io/docs/latest/operate/oss_and_stack/management/security/acl/). Since
Redis 7 a new user has no channel access unless the rules grant it (`&…`), so a role that subscribes needs one.
StackExchange.Redis runs a few commands at each handshake (`HELLO`, `ECHO` or `PING`, `CLIENT SETNAME`, `CLIENT
SETINFO`, `INFO`, `CLUSTER NODES`, `CONFIG GET`), which the rules above allow. It also reads a tie-breaker key,
`__Booksleeve_TieBreak`, which rules limited to `orders:*` refuse (a `NOPERM` in Redis's `ACL LOG`, harmless): add
`tieBreaker=` to the configuration string to skip it, or allow the key.

## Limits

- **Sentinel** configurations (`serviceName=`) are refused: StackExchange.Redis connects through a copy of the
  configuration there, which the holder cannot write the login into. Connect to the primary's endpoints.
- **Cluster** works the way StackExchange.Redis does (`ReauthenticateAsync` covers every node), but the
  `redis-database-plugin` manages users on the one host it is configured with: ACL users are per node in a Redis
  Cluster, so a cluster needs its ACLs shared some other way. Not tested here.
- A handshake that reads the user name and password just as a new dynamic user is written can sign in with a mismatched
  pair once; the next reconnect reads the matching pair.
- `IConnectionMultiplexer.ReauthenticateAsync` needs StackExchange.Redis 3.5 or later; the package depends on 3.6.

---

<!-- nav -->
- Previous: [Use RabbitMQ](rabbitmq.md)
- [Documentation home](../README.md)
- Next: [Use Python and SQLAlchemy](python-sqlalchemy.md)
