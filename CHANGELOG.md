# Changelog

All notable changes to this project are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). From 1.0.0 on, a breaking change to the public API (tracked
in each package's `PublicAPI.*.txt`) needs a new major version. All .NET packages in this repository share one
version. The Python package keeps its own version and
[changelog](https://github.com/masonlab-one/vault/blob/main/python/CHANGELOG.md).

## [Unreleased]

## [0.4.0] - 2026-12-26

### Added

- `VaultDatabaseOptions.ServeHeldLoginWhileVaultUnavailable` (default false): while the vault cannot be reached (a
  failed connection, a timeout, or a 5xx answer such as 503 when sealed), the held login keeps being served past its
  planned end, a dynamic lease's expiry or a static role's rotation, instead of failing every open. Reads do not wait
  for the vault; it is tried again every `FailureRetryDelay`, and the first login it serves replaces the held one. A
  login the database rejects is still dropped, and a vault refusal (4xx, such as 403) still fails. Every package built
  on the core provider (data sources, EF Core, MongoDB, Redis, RabbitMQ) gets it. Logs: event 19 (warning, once per
  outage), 20 (debug, each retry), 21 (the vault answered again), 22 (stopped serving the held login).
- `VaultDatabaseCredentialProvider.VaultUnavailableSince`: when serving the held login through an outage began, for a
  health check that reports Degraded.

### Changed

- Tested with the newest database releases as well as the oldest supported ones: PostgreSQL 17 and 19, SQL Server
  2022 and 2025, MySQL 8.4 and 9.7, MongoDB 8 and 9, and Oracle AI Database 26ai Free.

## [0.3.0] - 2026-12-21

### Added

- `VaultRoleKind.KeyValue`: a login kept in a KV version 2 secret (`GET {Mount}/data/{Role}`), for a vault that cannot
  reach the database. The password is read from `KeyValuePasswordKey` (default `password`), the user name from
  `KeyValueUsername` or the secret's `KeyValueUsernameKey` (default `username`). It is read again every
  `StaticRecheckInterval` and at once after a rejected login, and never expires, so a vault that is down keeps the last
  password in use. Every provider package takes it as it takes a static role; `NpgsqlDataSource` registration and
  `UseVaultCredentials` accept it.
- `VaultDatabaseOptions.KeyValueUsername`, `KeyValueUsernameKey` and `KeyValuePasswordKey`.
- Core: `VaultLeaseKeeper`, which reads a login again at each refresh time in the background, so a dynamic lease is
  renewed (or the next login issued) on time for a client that reads the login only when it connects. `onLogin` sees
  every login read; a failure is logged (event 18, `Keeping the database login fresh failed`) and retried after
  `FailureRetryDelay`. `DescribeFailure(exception)` returns log-safe text for a failure.
- `MasonLab.Vault.Database.MongoDB`: `VaultMongoClientOptions.KeepLoginFresh` (default false), which reads the login
  again in the background at each refresh time with a `VaultLeaseKeeper` started at the holder's first use, so an idle
  holder renews its dynamic lease and moves to the next login before the old one ends. The background reads stop when
  the holder is disposed. `VaultMongoClient.Create` takes an optional `ILogger<VaultMongoClient>` for failed reads;
  `AddVaultMongoClient` passes the container's.
- `MasonLab.Vault.RabbitMQ`: dynamic RabbitMQ users from the Vault or OpenBao RabbitMQ secrets engine
  (`{mount}/creds/{role}`, mount `rabbitmq` by default) for RabbitMQ.Client 7, built on the core's sign-in, leases and
  `LoginRetirement`. RabbitMQ.Client reads credentials only at a handshake, and RabbitMQ closes a deleted user's
  connections at once (`320 CONNECTION_FORCED`), so:
  - `VaultRabbitMQConnection` holds one connection per vault user. A new user (max TTL, lost lease, `ACCESS_REFUSED`)
    gets a new connection, set up by `ConnectionOpened`; the old one is closed after `RetiredConnectionDrainTime`
    (default 30 seconds) and only then its lease revoked. `KeepLoginFresh` (default on) renews the lease and makes the
    switch in the background. `ExecuteAsync` retries once on a refused or deleted user; an open refused with
    `ACCESS_REFUSED` reads a fresh user and opens once more; automatic recovery refused with `ACCESS_REFUSED` marks the
    login rejected so the next attempt signs in with a new user.
  - `VaultRabbitMQCredentialsProvider`, an `ICredentialsProvider` for any `ConnectionFactory` (Aspire's included), with
    background lease renewal and `Watch(connection)`.
  - `AddVaultRabbitMQ`, which reads the `VaultDatabaseOptions` named `VaultRabbitMQ` (so a database login and a
    RabbitMQ user can be registered side by side) and registers the holder over its own provider.
- `MasonLab.Vault.Redis`: `VaultRedisConnection`, rotating Redis ACL logins from the vault's `redis-database-plugin`
  (static and dynamic roles) for StackExchange.Redis 3.6. One `ConnectionMultiplexer` serves the holder's whole life:
  a new login is written into the multiplexer's configuration, so every reconnect signs in with it, and a new dynamic
  user is signed in on the open connections with `ReauthenticateAsync` (a RESP2 subscription connection is reconnected
  and resubscribed); the replaced lease is revoked after `RetiredLoginDrainTime` (default 30 seconds). Leases are
  renewed in the background (`KeepLoginFresh`). When the multiplexer stays disconnected after a failure, the holder
  signs in with its login on a second, short-lived multiplexer after `RejectedLoginCheckDelay` (default 2 seconds) and,
  when Redis rejects it (`WRONGPASS`), reads the login again. A rejected first connect and `ExecuteAsync` are retried
  once. `AddVaultRedis` registers the holder over its own provider (named `VaultDatabaseOptions` `VaultRedis`) and
  `IConnectionMultiplexer`. Sentinel configurations are refused.

## [0.2.0] - 2026-12-20

### Added

- `MasonLab.Vault.Database.MongoDB`: `VaultMongoClient`, which holds one `MongoClient` per login from the vault's
  `mongodb-database-plugin` (static and dynamic roles), since the MongoDB driver fixes a client's credential when it is
  built. A new login builds a new client and the replaced one is disposed after `RetiredClientDrainTime` (default 2
  minutes), its dynamic lease then revoked. `ExecuteAsync` retries an operation once on a rejected login
  (`MongoAuthenticationException`, error `18`, or error `13` with `requires authentication`), and every client marks its
  login rejected through the driver's connection and command failure events. `VaultMongoClientOptions` (auth source,
  drain time, settings set-up) and `AddVaultMongoClient`, which registers the holder and, when the connection string
  names a database, a transient `IMongoDatabase`.
- `MasonLab.Vault.Database.MongoDB.EntityFrameworkCore`: `UseVaultMongoDB` on `DbContextOptionsBuilder`, for the MongoDB
  EF Core provider (MongoDB.EntityFrameworkCore 10.1 on .NET 10, 11.0 on .NET 11), with one EF Core internal service
  provider per `VaultMongoClient` so a new client per rotation does not build a new one.
- `MasonLab.Vault.Database`: a `LoginRetirement(provider, drainTime)` constructor, for a drain time other than
  `RetiredPoolDrainTime`.

## [0.1.0] - 2026-12-20

### Added

- `MasonLab.Vault.Database` (core):
  - `VaultDatabaseCredentialProvider`: reads static (`static-creds`) and dynamic (`creds`) logins from the Vault or
    OpenBao database secrets engine, caches them until shortly after the next rotation or 2/3 of the lease, renews
    dynamic leases and issues a new login when the max TTL caps them, and shares one vault call between concurrent
    callers.
  - Token (direct or from a file), AppRole and Kubernetes auth, with token renewal and a new sign-in when the vault
    refuses the token.
  - `VaultDbDataSource`: a generic `DbDataSource` over any `DbProviderFactory` that writes the current login into the
    connection string, keeps one pool per login, clears and revokes replaced logins after a drain time, and retries an
    open once when the database rejects the login.
  - `DbDriverHooks`: connection string keys, the rejected-login test (SQLSTATE `28000`/`28P01` by default) and pool
    clearing, as a record that provider presets are built from.
  - `VaultDataSource`, the base class for driver-specific data sources, and `LoginRetirement`, which drains, cleans up
    and revokes replaced logins.
  - `AddVaultDatabaseCredentials` and `AddVaultDbDataSource` for Microsoft.Extensions.DependencyInjection.
- `MasonLab.Vault.Database.EntityFrameworkCore`: `VaultCredentialsInterceptor` and `UseVaultCredentials` on
  `DbContextOptionsBuilder`, for any EF Core relational provider: the login is written before EF Core opens a
  connection, and the open is retried once on a rejected login.
- `MasonLab.Vault.Database.Npgsql`: `VaultNpgsqlDataSource` (Npgsql's password provider, one data source per login, retry
  on `28P01`), `UseVaultCredentials` on `NpgsqlDataSourceBuilder` with rejected logins detected through Npgsql's
  connection-open trace, `VaultNpgsql.Hooks`, `AddVaultNpgsqlDataSource`.
- `MasonLab.Vault.Database.SqlClient`: `VaultSqlClient.Hooks` (error `18456`, `SqlConnection.ClearPool`),
  `VaultSqlClient.CreateDataSource`, `AddVaultSqlClientDataSource`.
- `MasonLab.Vault.Database.MySqlConnector`: `VaultMySqlDataSource` (password callback, one `MySqlDataSource` per user
  name, retry on `1045`), `UseVaultCredentials` on `MySqlDataSourceBuilder`, `VaultMySqlConnector.Hooks`,
  `AddVaultMySqlDataSource`.
- `MasonLab.Vault.Database.Oracle`: `VaultOracle.Hooks` (`ORA-01017`, `OracleConnection.ClearPool`),
  `VaultOracle.CreateDataSource`, `AddVaultOracleDataSource`.

[Unreleased]: https://github.com/masonlab-one/vault/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/masonlab-one/vault/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/masonlab-one/vault/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/masonlab-one/vault/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/masonlab-one/vault/releases/tag/v0.1.0
