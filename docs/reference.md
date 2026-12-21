# API reference

_Step 11 of 12 in the [reading order](README.md#reading-order)._

Every public type in the packages, the options they read, and the behaviour you can rely on. The core's namespaces
follow its layers: `MasonLab.Vault.Database.Domain` (values), `MasonLab.Vault.Database.Application` (options and driver
hooks) and `MasonLab.Vault.Database.Infrastructure` (vault, data sources and dependency injection). Each provider
package has one namespace named after it.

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
| `VaultMongoClient.Create(connectionString, provider, options)`, `VaultMongoClient.Create(settings, provider, options)` | MongoDB | The holder without dependency injection; `options` may be null. |
| `UseVaultMongoDB(client, databaseName)` on `DbContextOptionsBuilder` and `DbContextOptionsBuilder<TContext>` | MongoDB.EntityFrameworkCore | The MongoDB EF Core provider over the current login's client, with one internal service provider per `VaultMongoClient`. |

## Types you use

| Type | Package | What it is |
| --- | --- | --- |
| `VaultDatabaseCredentialProvider` | Core | Reads and refreshes the login. `GetCredentialsAsync()`, `GetCredentials()` (blocking), `Current`, `Invalidate()`, `RevokeAsync(login)`, `Options`, `TimeProvider`. Thread-safe; one per role. Takes an optional `HttpClient` (custom handler, private CA, proxy), `TimeProvider` and `ILogger`. |
| `VaultDataSource` | Core | The abstract base of every vault data source: a pool per login, retirement, one retry on a rejected login. `Provider`, `ConnectionString` (without a login). |
| `VaultDbDataSource` | Core | The generic data source: `Factory`, `Hooks`, `GetConnectionString()` (with the current login; never log it). |
| `DbDriverHooks` | Core | A record: `UsernameKey`, `PasswordKey`, `IsAuthenticationFailure`, `ClearPool`, `WithCredentials(...)`; `Default`; `IsSqlStateAuthenticationFailure`. |
| `LoginRetirement` | Core | Drains, cleans up and revokes replaced logins; used by the data sources, the interceptor and `VaultMongoClient`, usable by your own. `new LoginRetirement(provider)` drains for `RetiredPoolDrainTime`; `new LoginRetirement(provider, drainTime)` for a time of its own. `Pending` counts the logins waiting. |
| `DatabaseCredentials` | Core | A login: `Username`, `Password`, `Kind`, `LeaseId`, `Renewable`, `LeaseDuration`, `IssuedAt`, `RefreshAt`, `ExpiresAt`. `ToString()` leaves the password out. |
| `VaultDatabaseOptions` | Core | The options below, plus `Validate()` listing every problem. |
| `VaultRoleKind`, `VaultAuthMethod` | Core | `Static`, `Dynamic` or `KeyValue`; `Token`, `AppRole` or `Kubernetes`. |
| `VaultCredentialException` | Core | The vault did not serve a login. `StatusCode` holds the vault's HTTP status when it answered. |
| `VaultCredentialsInterceptor` | EntityFrameworkCore | The connection interceptor; `For(provider, [hooks])` returns the shared one. |
| `VaultNpgsqlDataSource`, `VaultNpgsql` | Npgsql | The data source (`Current` is the Npgsql data source of the current login; typed `OpenConnection`), and `Hooks`, `IsAuthenticationFailure`. |
| `VaultSqlClient` | SqlClient | `Hooks`, `IsAuthenticationFailure`, `LoginFailedError` (18456), `CreateDataSource`. |
| `VaultMySqlDataSource`, `VaultMySqlConnector` | MySqlConnector | The data source (typed `OpenConnection`), and `Hooks`, `IsAuthenticationFailure`. |
| `VaultOracle` | Oracle | `Hooks`, `IsAuthenticationFailure`, `InvalidLogonError` (1017), `CreateDataSource`. |
| `VaultMongoClient` | MongoDB | One `MongoClient` per login: `Current` (a snapshot; read it per operation), `GetClientAsync()`, `GetDatabase(name)`, `ExecuteAsync(operation, cancellationToken)` (one retry on a rejected login), `Provider`, `Options`, `IsAuthenticationFailure(exception)`, `AuthenticationFailedCode` (18), `UnauthorizedCode` (13), `Dispose`/`DisposeAsync` (the async one revokes a dynamic lease). |
| `VaultMongoClientOptions` | MongoDB | The MongoDB options below, plus `Validate()`. |
| `VaultMongoDbContextOptionsBuilderExtensions` | MongoDB.EntityFrameworkCore | `UseVaultMongoDB`. |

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
| `ConfigureSettings` | none | Further set-up of the `MongoClientSettings` (server API, TLS, logging, cluster events): runs once, on a copy, when the holder is created; every login's client is built from the result, and a credential set here is replaced. |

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

---

<!-- nav -->
- Previous: [Recover from a rejected login](flows/rejected-login.md)
- [Documentation home](README.md)
- Next: [Troubleshooting and FAQ](troubleshooting.md)
