# API reference

_Step 15 of 16 in the [reading order](README.md#reading-order)._

Every public type in the packages, the options they read, and the behaviour you can rely on. The core's namespaces
follow its layers: `MasonLab.Vault.Database.Domain` (values), `MasonLab.Vault.Database.Application` (options and driver
hooks) and `MasonLab.Vault.Database.Infrastructure` (vault, data sources and dependency injection). Each provider
package has one namespace named after it.

This page covers the .NET packages. The Python package's public API (providers, options, auth classes and
`use_vault_credentials`) is listed in [Use Python and SQLAlchemy](flows/python-sqlalchemy.md) and its
[README](https://github.com/masonlab-one/vault/blob/main/python/README.md).

## Calls you make

| Call | Package | What it does |
| --- | --- | --- |
| `AddVaultDatabaseCredentials([configureOptions])` | Core | Registers the provider. |
| `AddVaultDbDataSource(factory, connectionString, [configureOptions], [hooks])` | Core | Registers the provider and a generic data source. |
| `VaultDbDataSource.Create(factory, connectionString, provider, [hooks])` | Core | A generic data source without dependency injection. |
| `UseVaultCredentials(provider, [hooks])` on `DbContextOptionsBuilder` | EntityFrameworkCore | Adds the shared interceptor. See [Use EF Core](flows/entity-framework-core.md). |
| `AddVaultNpgsqlDataSource(connectionString, [configureOptions], [configureDataSource])` | Npgsql | Registers the provider and `VaultNpgsqlDataSource`. |
| `VaultNpgsqlDataSource.Create(connectionString, provider, [configure], [loggerFactory])` | Npgsql | A data source for static or dynamic roles. |
| `UseVaultCredentials(provider)` on `NpgsqlDataSourceBuilder` | Npgsql | A static role's login on a plain Npgsql data source. |
| `AddVaultSqlClientDataSource(connectionString, [configureOptions])`, `VaultSqlClient.CreateDataSource(connectionString, provider)` | SqlClient | The generic data source over SqlClient with its hooks. |
| `AddVaultMySqlDataSource(connectionString, [configureOptions], [configureDataSource])`, `VaultMySqlDataSource.Create(…)` | MySqlConnector | `VaultMySqlDataSource`. |
| `UseVaultCredentials(provider, [refreshInterval])` on `MySqlDataSourceBuilder` | MySqlConnector | A static role's login on a plain MySqlConnector data source. |
| `AddVaultOracleDataSource(connectionString, [configureOptions])`, `VaultOracle.CreateDataSource(connectionString, provider)` | Oracle | The generic data source over ODP.NET with its hooks. |
| `AddVaultMongoClient(connectionString, [configureOptions], [configureClient])` | MongoDB | Registers the provider, `VaultMongoClient` and, when the connection string names a database, a transient `IMongoDatabase`. Not `IMongoClient`. See [Use MongoDB](flows/mongodb.md). |
| `VaultMongoClient.Create(connectionString, provider, options, [logger])`, `VaultMongoClient.Create(settings, provider, options, [logger])` | MongoDB | The holder without dependency injection; `options` may be null. The `ILogger<VaultMongoClient>` logs failed background reads (`KeepLoginFresh`); null logs nothing. |
| `UseVaultMongoDB(client, databaseName)` on `DbContextOptionsBuilder` and `DbContextOptionsBuilder<TContext>` | MongoDB.EntityFrameworkCore | The MongoDB EF Core provider over the current login's client, with one internal service provider per `VaultMongoClient`. |
| `AddVaultRabbitMQ(connectionString, [configureOptions], [configureConnection])` | RabbitMQ | Registers `VaultRabbitMQConnection` over its own provider, from the `VaultDatabaseOptions` named `VaultRabbitMQ`. Not `IConnection`. See [Use RabbitMQ](flows/rabbitmq.md). |
| `VaultRabbitMQConnection.Create(connectionString, provider, options, logger)`, `VaultRabbitMQConnection.Create(factory, provider, options, logger)` | RabbitMQ | The holder without dependency injection; `options` and `logger` may be null. |
| `new VaultRabbitMQCredentialsProvider(provider, [keepLoginFresh], [logger])`, then `factory.CredentialsProvider = …` and `Watch(connection)` | RabbitMQ | The vault's user at every handshake of any `ConnectionFactory`, automatic recovery included. |
| `AddVaultRedis(configuration, [configureOptions], [configureConnection])` | Redis | Registers `VaultRedisConnection` over a provider of its own (named options `VaultRedis`) and the `IConnectionMultiplexer` it holds. See [Use Redis](flows/redis.md). |
| `VaultRedisConnection.Create(configuration, provider, options, logger)` | Redis | The holder without dependency injection, from a configuration string or `ConfigurationOptions`; `options` and `logger` may be null. |

## Types you use

| Type | Package | What it is |
| --- | --- | --- |
| `VaultDatabaseCredentialProvider` | Core | Reads and refreshes the login. `GetCredentialsAsync()`, `GetCredentials()` (blocking), `Current`, `Invalidate()`, `RevokeAsync(login)`, `VaultUnavailableSince` (set while a held login is served through a vault outage), `Options`, `TimeProvider`. Thread-safe; one per role. Takes an optional `HttpClient` (custom handler, private CA, proxy), `TimeProvider` and `ILogger`. |
| `VaultDataSource` | Core | The abstract base of every vault data source: a pool per login, retirement, one retry on a rejected login. `Provider`, `ConnectionString` (without a login). |
| `VaultDbDataSource` | Core | The generic data source: `Factory`, `Hooks`, `GetConnectionString()` (with the current login; never log it). |
| `DbDriverHooks` | Core | A record: `UsernameKey`, `PasswordKey`, `IsAuthenticationFailure`, `ClearPool`, `WithCredentials(...)`; `Default`; `IsSqlStateAuthenticationFailure`. |
| `LoginRetirement` | Core | Drains, cleans up and revokes replaced logins; used by the data sources, the interceptor and `VaultMongoClient`, usable by your own. `new LoginRetirement(provider)` drains for `RetiredPoolDrainTime`; `new LoginRetirement(provider, drainTime)` for a time of its own. `Pending` counts the logins waiting. |
| `VaultLeaseKeeper` | Core | Keeps a login fresh in the background for a client that reads it only when it connects (a broker or cache connection held open for hours): `new VaultLeaseKeeper(provider, [onLogin], [logger])`, `Start()` (once; later calls, and calls after disposal, do nothing), `DisposeAsync()` (stops the loop; revokes nothing). It reads the login at each `RefreshAt`, so a lease is renewed, or the next login issued, on time; `onLogin` sees every login read. A failure is logged (event 18) and retried after `FailureRetryDelay`. `DescribeFailure(exception)` returns log-safe text for a failure: never the message of an exception that may carry a URL. Used by the packages whose clients hold a connection open; usable by your own. |
| `DatabaseCredentials` | Core | A login: `Username`, `Password`, `Kind`, `LeaseId`, `Renewable`, `LeaseDuration`, `IssuedAt`, `RefreshAt`, `ExpiresAt`. `ToString()` leaves the password out. |
| `VaultDatabaseOptions` | Core | The options below, plus `Validate()` listing every problem. |
| `VaultRoleKind`, `VaultAuthMethod` | Core | `Static`, `Dynamic` or `KeyValue`; `Token`, `AppRole` or `Kubernetes`. |
| `VaultCredentialException` | Core | The vault did not serve a login. `StatusCode` holds the vault's HTTP status when it answered. |
| `VaultCredentialsInterceptor` | EntityFrameworkCore | The connection interceptor; `For(provider, [hooks])` returns the shared one. |
| `VaultNpgsqlDataSource`, `VaultNpgsql` | Npgsql | The data source (`Current` is the Npgsql data source of the current login; typed `OpenConnection`), and `Hooks`, `IsAuthenticationFailure`. |
| `VaultSqlClient` | SqlClient | `Hooks`, `IsAuthenticationFailure`, `LoginFailedError` (18456), `CreateDataSource`. |
| `VaultMySqlDataSource`, `VaultMySqlConnector` | MySqlConnector | The data source (typed `OpenConnection`), and `Hooks`, `IsAuthenticationFailure`. |
| `VaultOracle` | Oracle | `Hooks`, `IsAuthenticationFailure`, `InvalidLogonError` (1017), `CreateDataSource`. |
| `VaultMongoClient` | MongoDB | One `MongoClient` per login: `Current` (a snapshot; read it per operation), `GetClientAsync()`, `GetDatabase(name)`, `ExecuteAsync(operation, cancellationToken)` (one retry on a rejected login), `Provider`, `Options`, `IsAuthenticationFailure(exception)`, `AuthenticationFailedCode` (18), `UnauthorizedCode` (13), `Dispose`/`DisposeAsync` (both stop the background reads first; the async one revokes a dynamic lease). |
| `VaultMongoClientOptions` | MongoDB | The MongoDB options below, plus `Validate()`. |
| `VaultMongoDbContextOptionsBuilderExtensions` | MongoDB.EntityFrameworkCore | `UseVaultMongoDB`. |
| `VaultRabbitMQConnection` | RabbitMQ | One RabbitMQ connection per vault user: `GetConnectionAsync()` (a snapshot), `ExecuteAsync(operation, cancellationToken)` (one retry on a refused or deleted user), `Provider`, `Options`, `IsAuthenticationFailure(exception)`, `OptionsName` (`VaultRabbitMQ`), `DefaultMount` (`rabbitmq`), `ConnectionForcedCode` (320), `Create(uri or factory, provider, options, logger)`, `Dispose`/`DisposeAsync` (the async one revokes the leases). |
| `VaultRabbitMQConnectionOptions` | RabbitMQ | The RabbitMQ options below, plus `Validate()`. |
| `VaultRabbitMQCredentialsProvider` | RabbitMQ | RabbitMQ.Client's `ICredentialsProvider` over the vault: `GetCredentialsAsync()` (the current user, `ValidUntil` set to the time left on its lease), `Watch(connection)`, `Provider`, `Name`. Renews the lease in the background unless `keepLoginFresh` is false. |
| `VaultRabbitMQServiceCollectionExtensions` | RabbitMQ | `AddVaultRabbitMQ(connectionString, configureOptions, configureConnection)`. |
| `VaultRedisConnection` | Redis | One StackExchange.Redis multiplexer for life: `GetMultiplexerAsync()`, `GetMultiplexer()` (blocking), `ExecuteAsync(operation, cancellationToken)` (one retry after a rejected login was replaced), `Provider`, `Options`, `IsAuthenticationFailure(exception)`, `OptionsName` (`VaultRedis`), `Dispose`/`DisposeAsync` (the async one revokes a dynamic lease). |
| `VaultRedisConnectionOptions` | Redis | The Redis options below, plus `Validate()`. |

## Options

Configuration section `VaultDatabase` (`VaultDatabaseOptions.SectionName`) when bound from configuration.

| Option | Default | Meaning |
| --- | --- | --- |
| `Address` | required | The vault's address, such as `https://vault.internal:8200`. |
| `Namespace` | none | Sent as `X-Vault-Namespace`. |
| `Mount` | `database` | The database secrets engine mount (the KV version 2 mount for `KeyValue`); nested paths such as `platform/postgres` work. |
| `Role` | required | The role name, or for `KeyValue` the secret's path inside the mount. |
| `RoleKind` | `Static` | `Static` reads `static-creds/{role}`, `Dynamic` reads `creds/{role}`, `KeyValue` reads the KV v2 secret `data/{role}`. See [Use a key-value secret](flows/key-value-secret.md). |
| `KeyValueUsername` | none | `KeyValue`: a fixed user name, when the secret holds only the password. |
| `KeyValueUsernameKey` | `username` | `KeyValue`: the key of the user name in the secret, when `KeyValueUsername` is not set. |
| `KeyValuePasswordKey` | `password` | `KeyValue`: the key of the password in the secret. |
| `AuthMethod` | `Token` | See [Sign in to the vault](flows/sign-in.md). |
| `AuthMount` | `approle` / `kubernetes` | The auth method's mount. |
| `Token`, `TokenFile` | | Token auth. |
| `RoleId`, `SecretId`, `SecretIdFile` | | AppRole auth. |
| `KubernetesRole`, `KubernetesTokenFile` | `/var/run/secrets/kubernetes.io/serviceaccount/token` | Kubernetes auth. |
| `RefreshRatio` | 2/3 | Share of a lease or token TTL after which it is renewed or replaced (0.1 to 0.95). |
| `StaticRecheckInterval` | 1 minute | Longest a static or key-value password is reused without asking the vault. |
| `RotationGrace` | 2 seconds | Static roles: the old password is served this long after its scheduled rotation. |
| `FailureRetryDelay` | 15 seconds | After a failed background refresh, how long before the next try. |
| `ServeHeldLoginWhileVaultUnavailable` | false | Keep serving the held login past its end while the vault cannot be reached (no answer, a timeout, or 5xx such as 503 sealed). See [Ride out a vault outage](troubleshooting.md#ride-out-a-vault-outage). |
| `InvalidationGap` | 5 seconds | A login read after a rejection is not thrown away again within this time. |
| `RetiredPoolDrainTime` | 30 seconds | How long a replaced login's pool keeps serving before it is cleared and disposed. |
| `RevokeRetiredLeases` | true | Dynamic roles: revoke a replaced login's lease after the drain. |
| `RequestTimeout` | 10 seconds | Timeout of each vault call, for the `HttpClient` the provider creates. |
| `DataSourceName` | `vault:{Mount}/{Role}` | The name given to Npgsql and MySqlConnector data sources (their logs and traces), and for Npgsql the key that matches rejected logins. `EffectiveDataSourceName` returns the one in use. |

### MongoDB options

`VaultMongoClientOptions`, passed to `VaultMongoClient.Create` or set through `AddVaultMongoClient`'s `configureClient`.

| Option | Default | Meaning |
| --- | --- | --- |
| `AuthSource` | null | The database the vault's users live in. Null uses the connection string's `authSource`, else `admin` (`DefaultAuthSource`). |
| `RetiredClientDrainTime` | 2 minutes | How long a replaced login's `MongoClient` is kept before it is disposed (and a dynamic lease revoked). Used instead of `RetiredPoolDrainTime`. |
| `KeepLoginFresh` | false | Read the login again in the background at each refresh time (a `VaultLeaseKeeper` started at the holder's first use), so an idle holder renews its lease and moves to the next login before the old one ends. See [Keep the login fresh while idle](flows/mongodb.md#keep-the-login-fresh-while-idle). |
| `ConfigureSettings` | none | Further set-up of the `MongoClientSettings` (server API, TLS, logging, cluster events): runs once, on a copy, when the holder is created; every login's client is built from the result, and a credential set here is replaced. |

### RabbitMQ options

`VaultRabbitMQConnectionOptions`, passed to `VaultRabbitMQConnection.Create` or set through `AddVaultRabbitMQ`'s
`configureConnection`. `AddVaultRabbitMQ` reads the `VaultDatabaseOptions` named `VaultRabbitMQ`, whose `Mount` defaults
to `rabbitmq` and `RoleKind` to `Dynamic` (the engine has no static roles; a static role is refused).

| Option | Default | Meaning |
| --- | --- | --- |
| `RetiredConnectionDrainTime` | 30 seconds | How long a replaced user's connection keeps running before it is closed and its lease revoked. Used instead of `RetiredPoolDrainTime`. Keep it shorter than the time a re-issued lease has left. |
| `KeepLoginFresh` | true | Once the first connection is open, read the login at each refresh time in the background: the lease is renewed and a new user's connection opened without any read by the app. |
| `ConfigureFactory` | none | Further set-up of the `ConnectionFactory` (TLS, heartbeats, recovery, client name): runs once, when the holder is created. Its user name, password and credentials provider are replaced. |
| `ConnectionOpened` | none | Runs on every connection the holder opens, before it is handed out and before the old one drains: declare topology and start consumers here. |

### Redis options

`VaultRedisConnectionOptions`, passed to `VaultRedisConnection.Create` or set through `AddVaultRedis`'s
`configureConnection`. The vault options are the `VaultDatabaseOptions` instance named `VaultRedis`.

| Option | Default | Meaning |
| --- | --- | --- |
| `RetiredLoginDrainTime` | 30 seconds | Dynamic roles: how long a replaced user's lease is kept after the open connections were signed in as the new user, before it is revoked. Used instead of `RetiredPoolDrainTime`. |
| `KeepLoginFresh` | true | Read the login again at each refresh time in the background: leases renewed, new users signed in, rotated passwords in place before a reconnect needs them. |
| `RejectedLoginCheckDelay` | 2 seconds | How long the multiplexer must stay disconnected after a failure before its login is checked with a second, short-lived multiplexer. |
| `ConfigureOptions` | none | Further set-up of the holder's copy of the StackExchange.Redis `ConfigurationOptions`; a user name or password set here is replaced. |

## Behaviour you can rely on

- Concurrent callers share one vault call; a read never waits for the vault while the held login is before its expiry.
- A failed background refresh keeps the held login until it expires.
- Passwords, tokens and secret IDs never appear in logs or exception messages; error bodies from the vault are echoed
  only from its `errors` array, cut at 200 characters, and other bodies never.
- All times come from the `TimeProvider` you pass (or the container's), so tests can use `FakeTimeProvider`.

## Logs

| Event | Level | Message starts with |
| --- | --- | --- |
| 1 | Information | `The vault issued the database login` |
| 2 | Information | `The vault rotated the password of the database login` |
| 3 | Debug | `Read the … database login` |
| 4 | Debug | `Renewed the lease of the database login` |
| 5 | Information | `The lease of the database login … reached its maximum TTL` |
| 6 | Warning | `Refreshing the database login … failed, keeping it until` |
| 7 | Error | `Reading the database login from the vault failed` |
| 8 | Information | `The database rejected the password of the database login` |
| 9, 10 | Debug | `Signed in to the vault`, `Renewed the vault token` |
| 11 | Warning | `Revoking the lease of the retired database login … failed` |
| 12 | Information | `Switched to the database login` |
| 13, 14, 15 | Debug | lease revoked, renewal failed, token refused |
| 16 | Information | `The password of the database login … changed; the pool of the old password is drained` (for MongoDB: the old client) |
| 17 | Warning | `Cleaning up the retired database login … failed` |
| 18 | Warning | `Keeping the database login fresh failed` (from `VaultLeaseKeeper`, in the category of the logger given to it) |
| 19 | Warning | `The vault cannot be reached; serving the database login … past its planned end` (once per outage) |
| 20 | Debug | `The vault still cannot be reached after` (each retry during an outage) |
| 21 | Information | `The vault answered again after` |
| 22 | Warning | `Stopped serving the held database login` (the database rejected it, or the vault refused) |

`MasonLab.Vault.RabbitMQ` logs under `VaultRabbitMQConnection` (and `VaultRabbitMQCredentialsProvider`); its own events:

| Event | Level | Message starts with |
| --- | --- | --- |
| 1 | Information | `Opened a RabbitMQ connection as the vault user` |
| 2 | Information | `RabbitMQ refused the vault user` |
| 3 | Debug | `Closing the retired RabbitMQ connection of … failed` |

The core's events above use the word "database login" for a RabbitMQ user too. A failed background read
(`KeepLoginFresh`) is the core's event 18, logged in the package's category.

`MasonLab.Vault.Redis` logs under `VaultRedisConnection`'s own category, with its own event IDs:

| Event | Level | Message starts with |
| --- | --- | --- |
| 1 | Information | `Connected to Redis as the vault user` |
| 2 | Information | `Redis rejected the vault user` |
| 3 | Information | `Re-authenticated … Redis connections as the vault user` |
| 4 | Warning | `Re-authenticating the Redis connections as the vault user … failed` |
| 5 | Information | `The vault rotated the Redis password of` |
| 6, 7 | Debug | checking a login failed (Redis unreachable), closing a multiplexer failed |

A failed background read (`KeepLoginFresh`) is the core's event 18 (`Keeping the database login fresh failed`),
logged in the same category.

---

<!-- nav -->
- Previous: [Recover from a rejected login](flows/rejected-login.md)
- [Documentation home](README.md)
- Next: [Troubleshooting and FAQ](troubleshooting.md)
