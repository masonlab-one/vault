# Use MongoDB

_Step 5 of 15 in the [reading order](../README.md#reading-order)._

`MasonLab.Vault.Database.MongoDB` gives the MongoDB C# driver rotating logins from HashiCorp Vault's
`mongodb-database-plugin`, for static and dynamic roles. `MasonLab.Vault.Database.MongoDB.EntityFrameworkCore` adds the
MongoDB EF Core provider on top. They are separate packages, so an app on the plain driver does not take EF Core.

## Why a client per login

The MongoDB driver has no password callback: a `MongoClient` fixes its credential when it is built, and keeps it for
its life. So `VaultMongoClient` holds one `MongoClient` per login:

- The client is built at the first use, with `MongoCredential.CreateCredential(authSource, user, password)` on a copy
  of your settings. The auth source is `VaultMongoClientOptions.AuthSource`, else the connection string's
  `authSource`, else `admin`.
- When the vault serves a new login (a static role's rotated password, a dynamic role's new user), the next read of
  `Current` builds a new client.
- The replaced client keeps serving what is already running on it for `RetiredClientDrainTime` (default 2 minutes),
  then it is disposed and, for a dynamic role, its lease is revoked.

MongoDB keeps a connection that already signed in working after its user's password changes, so a static rotation does
not break operations in flight. Dropping a user (a revoked dynamic lease) does: the connection's next command fails with
`requires authentication`.

## Set up

```csharp
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.MongoDB;

builder.Services.AddVaultMongoClient(
    "mongodb://mongo.internal:27017/orders?tls=true", // no user name or password: they come from the vault
    options =>
    {
        options.Address = new Uri("https://vault.internal:8200");
        options.Role = "orders-app";
        options.RoleKind = VaultRoleKind.Dynamic;
        options.AuthMethod = VaultAuthMethod.Kubernetes;
        options.KubernetesRole = "orders";
    },
    client => client.RetiredClientDrainTime = TimeSpan.FromMinutes(5));
```

This registers, as singletons, the `VaultDatabaseCredentialProvider` and the `VaultMongoClient`. When the connection
string names a database (`orders` above), `IMongoDatabase` is registered as transient, read from the current client at
each resolution.

`IMongoClient` is not registered, on purpose. `IMongoClient` is `IDisposable`: a transient or scoped registration would
let the container dispose the shared client at the end of a scope, and a singleton would never follow a rotation.

## Use the client

A client read from `Current` is a snapshot. Read it again for each operation or unit of work; never keep it in a field
or a singleton.

```csharp
public sealed class Orders(VaultMongoClient mongo)
{
    public Task<long> CountAsync(CancellationToken cancellationToken) =>
        mongo.ExecuteAsync(
            (client, token) => client.GetDatabase("orders").GetCollection<Order>("orders")
                .CountDocumentsAsync(FilterDefinition<Order>.Empty, cancellationToken: token),
            cancellationToken);
}
```

| Member | What it does |
| --- | --- |
| `Current` | The current login's client. Blocks only when the vault must be asked. |
| `GetClientAsync()` | The same, waiting for the vault asynchronously. |
| `GetDatabase(name)` | `Current.GetDatabase(name)`. |
| `ExecuteAsync(operation, cancellationToken)` | Runs the operation and, when MongoDB rejects the login, runs it once more on a fresh login's client. |

`ExecuteAsync` may run the delegate twice. A rejected login means the step that failed did not reach the database,
but earlier steps in the same delegate did: keep each call to one operation, or to steps that are safe to repeat.

## Keep the login fresh while idle

By default the holder reads the login only when an operation asks for a client. An app that sits idle lets its dynamic
lease run out unrenewed: the vault drops the user, and the first operation after the idle spell waits for the vault to
issue a new login. An operation that lands as a lease ends can still be handed a user the vault is dropping; it is
rejected once and, through `ExecuteAsync`, retried (a snapshot client from `Current` or `IMongoDatabase` just fails).

Set `KeepLoginFresh` to have the holder read the login in the background at each refresh time, with the core's
`VaultLeaseKeeper`:

```csharp
builder.Services.AddVaultMongoClient(
    "mongodb://mongo.internal:27017/orders?tls=true",
    options => { /* as above */ },
    client => client.KeepLoginFresh = true);
```

- The lease is renewed while the app is idle and, once the role's max TTL caps it, the next login is issued before the
  old one ends. The holder then moves to it as a read of `Current` would: it builds the new login's client and retires
  the old one after `RetiredClientDrainTime`.
- A static role's rotated password is picked up the same way, at the next refresh time.
- The background reads start at the holder's first use, not when it is created, so creating the holder still reads
  nothing from the vault. They stop when the holder is disposed, before its clients are.
- A failed background read is logged (core event 18, `Keeping the database login fresh failed`) in the category of
  `ILogger<VaultMongoClient>` and tried again after `FailureRetryDelay`; `AddVaultMongoClient` takes that logger from
  the container, and `VaultMongoClient.Create` takes it as an optional fourth argument.

Turn it on for an app with idle spells longer than a dynamic role's lease (a worker woken by a schedule, an admin API
with little traffic). It is off by default: an app with steady traffic reads the login often enough without it, and the
background reads cost one vault call per refresh time for as long as the holder lives.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant App
    participant H as VaultMongoClient
    participant Provider as VaultDatabaseCredentialProvider
    participant Bao as Vault
    participant Old as MongoClient (old login)
    participant New as MongoClient (new login)
    participant DB as MongoDB

    App->>H: ExecuteAsync(operation)
    H->>Provider: current login
    Provider-->>H: login (cached, or read from the vault)
    H->>Old: operation
    Old->>DB: authenticate a new connection
    DB-->>Old: AuthenticationFailed (18)
    Old-->>H: MongoAuthenticationException
    H->>Provider: invalidate, read again
    Provider->>Bao: static-creds or creds
    Bao-->>Provider: fresh login
    H->>New: build the client, run the operation once more
    New->>DB: authenticate with the fresh login
    DB-->>App: result
    Note over H,Old: after RetiredClientDrainTime: dispose the old client, revoke a dynamic lease
```

## How a rejection is recognised

`VaultMongoClient.IsAuthenticationFailure` looks through the exception chain for:

| Exception | When |
| --- | --- |
| `MongoAuthenticationException` | The driver could not authenticate a new connection: wrong password, or the user is gone. |
| `MongoCommandException` with code `18` (`AuthenticationFailed`) | The server refused the credential. |
| `MongoCommandException` with code `13` (`Unauthorized`) and `requires authentication` | A connection that had signed in lost its user: a revoked dynamic login. A missing privilege (`not authorized on …`) is not a rejected login and is never retried. |

Two signals act on it:

1. **`ExecuteAsync`**: the rejection is caught, the login invalidated and read again, and the operation run once more.
2. **Every client the holder builds** subscribes to the driver's `ConnectionOpeningFailedEvent` and
   `CommandFailedEvent`. A rejection on the client of the login in use marks that login rejected, even when the
   operation ran on a snapshot (`Current`, `IMongoDatabase`, EF Core). That operation still fails; the next read of
   `Current` gets a fresh login and a new client. Failures on a retiring client are ignored.

As on every path, a login read after a rejection is kept for `InvalidationGap` (default 5 s), so a vault that keeps
serving a wrong password costs one read per gap.

## EF Core

```csharp
using MasonLab.Vault.Database.MongoDB.EntityFrameworkCore;

builder.Services.AddVaultMongoClient("mongodb://mongo.internal:27017", options => { /* as above */ });
builder.Services.AddDbContext<OrdersDb>((sp, o) =>
    o.UseVaultMongoDB(sp.GetRequiredService<VaultMongoClient>(), "orders"));
```

- `UseVaultMongoDB` calls the provider's `UseMongoDB(client.Current, databaseName)`. A context keeps the client it was
  built with, so options must be built per context: `AddDbContext` builds them per scope. With `AddDbContextFactory`,
  pass `ServiceLifetime.Scoped` and resolve the factory per scope; the default singleton factory would keep its first
  client for life.
- The MongoDB provider compares the client by reference when EF Core decides whether two contexts can share an internal
  service provider. Every rotation would build a new one, each with its own model and query cache, kept for the life of
  the process, and the twenty-first would fail with `ManyServiceProvidersCreatedWarning`. So `UseVaultMongoDB` gives
  each `VaultMongoClient` one internal service provider (`UseInternalServiceProvider`), unless you set one yourself.
- Because of that internal service provider, contexts that share a holder must agree on the options EF Core keeps per
  internal service provider (`EnableSensitiveDataLogging`, `EnableDetailedErrors`), and `ReplaceService` is not
  available. If you need either, build your own internal provider with `AddEntityFrameworkMongoDB()` and pass it with
  `UseInternalServiceProvider` before `UseVaultMongoDB`.
- Further MongoDB provider options go through `new MongoDbContextOptionsBuilder(o)`.
- A context does not retry a rejected login. Run the unit of work through `ExecuteAsync` to get the retry: the second
  run builds its context in a new scope, over the fresh client.

```csharp
await mongo.ExecuteAsync(
    async (_, token) =>
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrdersDb>();
        db.Orders.Add(order);
        await db.SaveChangesAsync(token);
    },
    cancellationToken);
```

## Vault set-up

```sh
vault secrets enable database
vault write database/config/orders \
    plugin_name=mongodb-database-plugin \
    connection_url="mongodb://{{username}}:{{password}}@mongo.internal:27017/admin?tls=true" \
    username="vault-admin" password="…" allowed_roles="orders-app,orders-static"

# Dynamic: a user per lease, created in admin with readWrite on orders.
vault write database/roles/orders-app db_name=orders default_ttl=1h max_ttl=24h \
    creation_statements='{ "db": "admin", "roles": [{ "role": "readWrite", "db": "orders" }] }'

# Static: an existing user whose password the vault rotates.
vault write database/static-roles/orders-static db_name=orders username="orders_app" rotation_period=24h
```

The vault's own user needs `createUser`, `dropUser`, `changePassword` and `grantRole` on the databases involved (the
built-in `userAdminAnyDatabase` role covers them). The `db` of `creation_statements` is where the users are created, and
must match the app's auth source (`admin` by default).

OpenBao ships no MongoDB plugin (its 2.7 image has none), so this package is tested against HashiCorp Vault only.

## Limits

- Building a `MongoClient` starts its monitoring of the cluster; one is built per login, not per operation.
- Keep `RetiredClientDrainTime` longer than your longest operation, cursor or session; work still running on a client
  when it is disposed fails.
- A rotation with no traffic is noticed at the next read of `Current`, not before, unless `KeepLoginFresh` is on.

---

<!-- nav -->
- Previous: [Use EF Core](entity-framework-core.md)
- [Documentation home](../README.md)
- Next: [Use RabbitMQ](rabbitmq.md)
