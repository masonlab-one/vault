# Changelog

All notable changes to this project are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). From 1.0.0 on, a breaking change to the public API (tracked
in each package's `PublicAPI.*.txt`) needs a new major version. All packages in this repository share one version.

## [Unreleased]

### Added

- `VaultRoleKind.KeyValue`: a login kept in a KV version 2 secret (`GET {Mount}/data/{Role}`), for a vault that cannot
  reach the database. The password is read from `KeyValuePasswordKey` (default `password`), the user name from
  `KeyValueUsername` or the secret's `KeyValueUsernameKey` (default `username`). It is read again every
  `StaticRecheckInterval` and at once after a rejected login, and never expires, so a vault that is down keeps the last
  password in use. Every provider package takes it as it takes a static role; `NpgsqlDataSource` registration and
  `UseVaultCredentials` accept it.
- `VaultDatabaseOptions.KeyValueUsername`, `KeyValueUsernameKey` and `KeyValuePasswordKey`.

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

[Unreleased]: https://github.com/masonlab-one/vault/compare/v0.2.0...HEAD
[0.2.0]: https://github.com/masonlab-one/vault/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/masonlab-one/vault/releases/tag/v0.1.0
