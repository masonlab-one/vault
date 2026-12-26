<p align="center"><img src="https://raw.githubusercontent.com/masonlab-one/vault/main/assets/logo.png" alt="MasonLab" width="96"></p>

# MasonLab.Vault.Database

[![CI](https://github.com/masonlab-one/vault/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/masonlab-one/vault/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/vpre/MasonLab.Vault.Database?label=NuGet)](https://www.nuget.org/packages/MasonLab.Vault.Database)
[![NuGet downloads](https://img.shields.io/nuget/dt/MasonLab.Vault.Database?label=downloads)](https://www.nuget.org/packages/MasonLab.Vault.Database)
[![.NET](https://img.shields.io/badge/.NET-10.0%20%7C%2011.0-512BD4)](https://dotnet.microsoft.com/)
[![License: MIT OR Apache-2.0](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](https://github.com/masonlab-one/vault#licence)
[![Docs](https://img.shields.io/badge/docs-docs.masonlab.one-2563EB)](https://docs.masonlab.one/packages/vault/)

Rotating database credentials for .NET, straight from the
[HashiCorp Vault](https://developer.hashicorp.com/vault/docs/secrets/databases) or
[OpenBao](https://openbao.org/docs/secrets/databases/) database secrets engine, for any ADO.NET driver, any EF Core
relational provider, MongoDB (the C# driver and its EF Core provider), and Redis (StackExchange.Redis); and dynamic
RabbitMQ users from the [RabbitMQ secrets engine](https://developer.hashicorp.com/vault/docs/secrets/rabbitmq) for
RabbitMQ.Client.

The database secrets engine is the standard way to stop shipping a fixed database password: the vault rotates a static
role's password on a schedule, or creates a short-lived login for every lease of a dynamic role. The app then has to
keep up. Read the password once at start-up and the app breaks at the first rotation; re-read it on every connection
and the vault takes the load of your connection pool.

These packages keep up for you:

- **Static roles** (`GET {mount}/static-creds/{role}`): the password is cached until a little after the vault's next
  rotation, and read again in the background.
- **Dynamic roles** (`GET {mount}/creds/{role}`): the lease is renewed before it expires; when the role's max TTL caps
  it, a new login is issued while the old one still works, a new pool is built for it, and the old pool is drained,
  cleared and its lease revoked.
- **Key-value secrets** (`GET {mount}/data/{path}`, KV version 2): for a vault that cannot reach the database, a fixed
  login kept in a secret is read again every minute, so a new version is used without a restart, and the last password
  stays in use while the vault is down.
- **A vault outage** (opt-in `ServeHeldLoginWhileVaultUnavailable`): while the vault cannot be reached or is sealed, the
  held login keeps being used past its end, until the vault answers or the database rejects it.
- **A rejected login** (PostgreSQL `28P01`, SQL Server `18456`, MySQL `1045`, Oracle `ORA-01017`, MongoDB `18`,
  RabbitMQ `ACCESS_REFUSED`, Redis `WRONGPASS`, or any driver's SQLSTATE `28000`), after a rotation made by hand or a
  revoked lease, makes the next read go to the vault, and the open (or MongoDB, RabbitMQ or Redis operation) is retried
  once with the fresh login.
- **RabbitMQ users** (`GET {mount}/creds/{role}` on the RabbitMQ secrets engine): one connection per user, the lease
  renewed in the background, and a new user's connection opened before the old lease ends; the old connection is
  drained, closed and its user revoked.
- **Token, AppRole and Kubernetes** auth, tokens renewed before they expire.
- Plain `HttpClient` and source-generated `System.Text.Json`: no Vault SDK dependency, Vault and OpenBao alike. Time
  comes from an injected `TimeProvider`; logs go to `ILogger` and never hold a password, token or secret ID.

## Packages

A generic core works with any ADO.NET driver; provider packages override it with the driver's own hooks.

| Package | Use it for | What it adds over the generic path |
| --- | --- | --- |
| [`MasonLab.Vault.Database`](https://www.nuget.org/packages/MasonLab.Vault.Database) | Any ADO.NET driver (`DbProviderFactory`) | The core: vault sign-in, credential provider, leases, rotation, revocation, and `VaultDbDataSource`, which writes the current login into the connection string and keeps one pool per login. |
| [`MasonLab.Vault.Database.EntityFrameworkCore`](https://www.nuget.org/packages/MasonLab.Vault.Database.EntityFrameworkCore) | Any EF Core relational provider | `UseVaultCredentials(...)`: a connection interceptor that writes the login before EF Core opens a connection and retries once on a rejected login. |
| [`MasonLab.Vault.Database.Npgsql`](https://www.nuget.org/packages/MasonLab.Vault.Database.Npgsql) | PostgreSQL with Npgsql | Npgsql's password provider (one pool for a static role's life), a data source per dynamic login, `28P01` caught by Npgsql's own connect span, `UseVaultCredentials` on `NpgsqlDataSourceBuilder`. |
| [`MasonLab.Vault.Database.SqlClient`](https://www.nuget.org/packages/MasonLab.Vault.Database.SqlClient) | SQL Server with Microsoft.Data.SqlClient | Error `18456` as the rejected login, `SqlConnection.ClearPool` for replaced logins. |
| [`MasonLab.Vault.Database.MySqlConnector`](https://www.nuget.org/packages/MasonLab.Vault.Database.MySqlConnector) | MySQL and MariaDB with MySqlConnector | MySqlConnector's password callback (no new pool when a static password rotates), a `MySqlDataSource` per dynamic login, error `1045`, `ClearPool`, `UseVaultCredentials` on `MySqlDataSourceBuilder`. |
| [`MasonLab.Vault.Database.Oracle`](https://www.nuget.org/packages/MasonLab.Vault.Database.Oracle) | Oracle with Oracle.ManagedDataAccess.Core | `ORA-01017` as the rejected login, `OracleConnection.ClearPool` for replaced logins. |
| [`MasonLab.Vault.Database.MongoDB`](https://www.nuget.org/packages/MasonLab.Vault.Database.MongoDB) | MongoDB with MongoDB.Driver | `VaultMongoClient`: one `MongoClient` per login (the driver has no password callback), a new client when the login changes, the old one disposed after a drain time, `ExecuteAsync` with one retry on a rejected login, `AddVaultMongoClient`. |
| [`MasonLab.Vault.Database.MongoDB.EntityFrameworkCore`](https://www.nuget.org/packages/MasonLab.Vault.Database.MongoDB.EntityFrameworkCore) | The MongoDB EF Core provider | `UseVaultMongoDB(...)`: the current login's client per context, one EF Core internal service provider per holder so rotations do not pile them up. |
| [`MasonLab.Vault.RabbitMQ`](https://www.nuget.org/packages/MasonLab.Vault.RabbitMQ) | RabbitMQ with RabbitMQ.Client 7, from the RabbitMQ secrets engine | `VaultRabbitMQConnection`: one connection per vault user (RabbitMQ.Client reads credentials only at a handshake), a new connection for a new user with `ConnectionOpened` to move consumers, the old one drained, closed and revoked, `ExecuteAsync` with one retry on `ACCESS_REFUSED` or a deleted user, `AddVaultRabbitMQ`; `VaultRabbitMQCredentialsProvider` for any `ConnectionFactory`. Not a database, hence not `MasonLab.Vault.Database.*`; it builds on the same core. |
| [`MasonLab.Vault.Redis`](https://www.nuget.org/packages/MasonLab.Vault.Redis) | Redis with StackExchange.Redis (`redis-database-plugin`) | `VaultRedisConnection`: one `ConnectionMultiplexer` for life; a new login is written into its configuration and a new dynamic user signed in on the open connections (`AUTH`), a login Redis rejects on reconnect (`WRONGPASS`) is read again, `AddVaultRedis` registers `IConnectionMultiplexer` too. |

SQLite has no database logins, so there is nothing for the vault to issue: no package, and none needed. Any other
driver (MySql.Data, Snowflake, ClickHouse, …) works with the core and `DbDriverHooks`.

## Install

```bash
dotnet add package MasonLab.Vault.Database.SqlClient            # or .Npgsql, .MySqlConnector, .Oracle
dotnet add package MasonLab.Vault.Database.EntityFrameworkCore  # with EF Core
dotnet add package MasonLab.Vault.Database.MongoDB              # MongoDB
dotnet add package MasonLab.Vault.Database.MongoDB.EntityFrameworkCore  # MongoDB with EF Core
dotnet add package MasonLab.Vault.RabbitMQ                      # RabbitMQ
dotnet add package MasonLab.Vault.Redis                         # Redis (StackExchange.Redis)
```

Targets .NET 10 and 11 (works on any later version). The EF Core packages follow EF Core's majors: EF Core 10 on .NET
10, EF Core 11 on .NET 11 (for MongoDB, MongoDB.EntityFrameworkCore 10.1 and 11.0).

## Use

### With dependency injection

```csharp
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.SqlClient;

builder.Services.AddVaultSqlClientDataSource(
    "Server=sql.internal;Database=orders;Encrypt=True", // no user name or password: they come from the vault
    options =>
    {
        options.Address = new Uri("https://vault.internal:8200");
        options.Role = "orders-app";
        options.RoleKind = VaultRoleKind.Dynamic;      // or Static (the default), or KeyValue
        options.AuthMethod = VaultAuthMethod.Kubernetes;
        options.KubernetesRole = "orders";
    });

// Inject DbDataSource and open connections as usual.
```

Each provider package has its own `Add…DataSource` (`AddVaultNpgsqlDataSource`, `AddVaultMySqlDataSource`,
`AddVaultOracleDataSource`); the core has `AddVaultDbDataSource(factory, connectionString, …)` for any driver. Options
can come from configuration instead:

```csharp
builder.Services.Configure<VaultDatabaseOptions>(builder.Configuration.GetSection(VaultDatabaseOptions.SectionName));
builder.Services.AddVaultSqlClientDataSource(builder.Configuration.GetConnectionString("orders")!);
```

```json
{
  "VaultDatabase": {
    "Address": "https://vault.internal:8200",
    "Role": "orders-app",
    "RoleKind": "Static",
    "AuthMethod": "AppRole",
    "RoleId": "…",
    "SecretIdFile": "/run/secrets/orders-secret-id"
  }
}
```

### With EF Core

```csharp
using MasonLab.Vault.Database.EntityFrameworkCore;
using MasonLab.Vault.Database.Infrastructure;
using MasonLab.Vault.Database.SqlClient;

builder.Services.AddVaultDatabaseCredentials(options => { /* as above */ });
builder.Services.AddDbContext<OrdersDb>((sp, o) => o
    .UseSqlServer("Server=sql.internal;Database=orders;Encrypt=True")
    .UseVaultCredentials(sp.GetRequiredService<VaultDatabaseCredentialProvider>(), VaultSqlClient.Hooks));
```

The same works with `UseNpgsql`, `UseOracle`, `UseMySQL` or any relational provider; pass the provider package's
`Hooks` (`VaultNpgsql.Hooks`, `VaultOracle.Hooks`, `VaultMySqlConnector.Hooks`) or leave them out for the generic
defaults. With Npgsql, `UseNpgsql(sp.GetRequiredService<VaultNpgsqlDataSource>())` works too.

### With MongoDB

```csharp
using MasonLab.Vault.Database.MongoDB;

builder.Services.AddVaultMongoClient(
    "mongodb://mongo.internal:27017/orders", // no user name or password: they come from the vault
    options => { /* VaultDatabaseOptions, as above */ });

// Inject VaultMongoClient and read the client per operation: a client read from Current is a snapshot.
public sealed class Orders(VaultMongoClient mongo)
{
    public Task<long> CountAsync(CancellationToken ct) =>
        mongo.ExecuteAsync((client, token) => client.GetDatabase("orders").GetCollection<Order>("orders")
            .CountDocumentsAsync(FilterDefinition<Order>.Empty, cancellationToken: token), ct);
}
```

With EF Core, `MasonLab.Vault.Database.MongoDB.EntityFrameworkCore` adds `UseVaultMongoDB`:
`AddDbContext<OrdersDb>((sp, o) => o.UseVaultMongoDB(sp.GetRequiredService<VaultMongoClient>(), "orders"))`. See
[Use MongoDB](https://github.com/masonlab-one/vault/blob/main/docs/flows/mongodb.md) for why `IMongoClient` is not
registered, the drain time, and the EF Core details.

### With RabbitMQ

```csharp
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.RabbitMQ;

builder.Services.AddVaultRabbitMQ(
    "amqps://rabbit.internal:5671/orders", // no user name or password: they come from the vault
    options =>
    {
        options.Address = new Uri("https://vault.internal:8200");
        options.Role = "orders-app";            // Mount rabbitmq and a dynamic role by default
        options.AuthMethod = VaultAuthMethod.Kubernetes;
        options.KubernetesRole = "orders";
    },
    connection => connection.ConnectionOpened = StartConsumersAsync); // runs on each new user's connection

// Inject VaultRabbitMQConnection and read the connection per unit of work.
public sealed class OrderEvents(VaultRabbitMQConnection rabbit)
{
    public Task PublishAsync(ReadOnlyMemory<byte> body, CancellationToken ct) =>
        rabbit.ExecuteAsync(async (connection, token) =>
        {
            await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
            await channel.BasicPublishAsync("orders", "created", body, token);
        }, ct);
}
```

`AddVaultRabbitMQ` reads the `VaultDatabaseOptions` named `VaultRabbitMQ`, so a database login and a RabbitMQ user can
be registered side by side. RabbitMQ closes a deleted user's connections at once, so the old user is revoked only after
its connection is drained and closed. See
[Use RabbitMQ](https://github.com/masonlab-one/vault/blob/main/docs/flows/rabbitmq.md) for the design, the credentials
provider for factories built elsewhere (Aspire's client integration), and the vault set-up.

### With Redis

```csharp
using MasonLab.Vault.Redis;

builder.Services.AddVaultRedis(
    "redis.internal:6379,ssl=true", // no user name or password: they come from the vault
    options => { /* VaultDatabaseOptions, as above, read from the named instance "VaultRedis" */ });

// Inject IConnectionMultiplexer as usual: it is the same instance through every rotation.
public sealed class Carts(IConnectionMultiplexer redis)
{
    public Task<RedisValue> GetAsync(string id) => redis.GetDatabase().StringGetAsync($"cart:{id}");
}
```

See [Use Redis](https://github.com/masonlab-one/vault/blob/main/docs/flows/redis.md) for the ASP.NET Core Redis cache,
how a rejected login is detected, and the ACL rules a role needs.

### Any other ADO.NET driver

```csharp
using var provider = new VaultDatabaseCredentialProvider(options);
await using var dataSource = VaultDbDataSource.Create(SomeClientFactory.Instance, "Server=db.internal", provider,
    DbDriverHooks.Default with
    {
        UsernameKey = "uid",
        PasswordKey = "pwd",
        IsAuthenticationFailure = e => e is SomeException { Code: 1045 },
        ClearPool = connection => SomeConnection.ClearPool((SomeConnection)connection),
    });
```

## Python

[`masonlab-vault-sqlalchemy`](https://pypi.org/project/masonlab-vault-sqlalchemy/) brings the same behaviour to
SQLAlchemy 2 engines, synchronous and asyncio (`pip install masonlab-vault-sqlalchemy`). It lives in
[python/](https://github.com/masonlab-one/vault/tree/main/python) and has its own version and changelog; see
[its README](https://github.com/masonlab-one/vault/blob/main/python/README.md) and
[Use Python and SQLAlchemy](https://github.com/masonlab-one/vault/blob/main/docs/flows/python-sqlalchemy.md).

## Node.js

[`@masonlab/vault`](https://www.npmjs.com/package/@masonlab/vault) brings the same behaviour to node-postgres and
mysql2 pools, and to Prisma, Drizzle and Kysely on top of them (`npm install @masonlab/vault`). It lives in
[node/](https://github.com/masonlab-one/vault/tree/main/node) and has its own version and changelog; see
[its README](https://github.com/masonlab-one/vault/blob/main/node/README.md) and
[Use Node.js](https://github.com/masonlab-one/vault/blob/main/docs/flows/node.md).

## How the login stays fresh

| Role | Read | Refreshed | When the database rejects the login |
| --- | --- | --- | --- |
| Static | at the first connection | in the background at the recheck interval (default 1 min) and a moment after each scheduled rotation | the next read goes to the vault and the open is retried once |
| Key-value | at the first connection | in the background at the recheck interval (default 1 min); never expires | the next read goes to the vault and the open is retried once |
| Dynamic | at the first connection | lease renewed at 2/3 of its TTL; a new login when the max TTL caps the renewal or the issuing token is replaced | a new login is issued and the open retried once |

Concurrent callers share one vault call. A login past its refresh time keeps being served while the refresh runs, and a
failed background refresh keeps it until it expires, so a vault restart does not take the database down with it.

## Documentation

Full guides, one page per flow with diagrams, the API reference and troubleshooting:
[docs.masonlab.one/packages/vault](https://docs.masonlab.one/packages/vault/). The same pages live in
[docs/](https://github.com/masonlab-one/vault/tree/main/docs).

## Compatibility

| Server | Package | Tested against |
| --- | --- | --- |
| PostgreSQL 17 and 19 | Npgsql, core (generic), EF Core (Npgsql provider) | OpenBao 2.7 and HashiCorp Vault 2.2 |
| SQL Server 2022 and 2025 | SqlClient, EF Core (SQL Server provider) | HashiCorp Vault 2.2 (OpenBao ships no SQL Server plugin) |
| MySQL 8.4 LTS and 9.7 LTS | MySqlConnector, EF Core (MySql.EntityFrameworkCore, .NET 10 only) | OpenBao 2.7 and HashiCorp Vault 2.2 |
| Oracle AI Database 26ai Free | Oracle, EF Core (Oracle provider) | The vault HTTP API simulated in the test suite, against a real Oracle database: neither vault image ships the Oracle plugin, which needs Oracle Instant Client |
| MongoDB 8 and 9 | MongoDB, MongoDB.EntityFrameworkCore | HashiCorp Vault 2.2 (OpenBao ships no MongoDB plugin) |
| RabbitMQ 4 (management plugin) | RabbitMQ (RabbitMQ.Client 7.3) | OpenBao 2.7 and HashiCorp Vault 2.2 (RabbitMQ secrets engine) |
| Redis 8 (ACLs) | Redis (StackExchange.Redis 3.6), with the ASP.NET Core Redis cache | OpenBao 2.7 and HashiCorp Vault 2.2 |

All on .NET 10 and 11.

## Contributing

See [CONTRIBUTING.md](https://github.com/masonlab-one/vault/blob/main/CONTRIBUTING.md). Security issues: see
[SECURITY.md](https://github.com/masonlab-one/vault/blob/main/SECURITY.md).

## Licence

Licensed under either of [MIT](https://github.com/masonlab-one/vault/blob/main/LICENSE-MIT) or
[Apache-2.0](https://github.com/masonlab-one/vault/blob/main/LICENSE-APACHE), at your option. Vault is a
trademark of HashiCorp; OpenBao is a Linux Foundation project. This package is not affiliated with either.
