# Register a data source

_Step 3 of 10 in the [reading order](../README.md#reading-order)._

Every package registers the same way: a `VaultDatabaseCredentialProvider` singleton, a data source, and
`DbDataSource` pointing at it. This page lists them and the ways to build a data source without dependency injection.

## With dependency injection

| Package | Call | Registers |
| --- | --- | --- |
| Core | `AddVaultDatabaseCredentials([configureOptions])` | `VaultDatabaseCredentialProvider` only (for EF Core or your own data source). |
| Core | `AddVaultDbDataSource(factory, connectionString, [configureOptions], [hooks])` | The provider, `VaultDbDataSource`, `DbDataSource`. |
| SqlClient | `AddVaultSqlClientDataSource(connectionString, [configureOptions])` | The provider, `VaultDbDataSource` over `SqlClientFactory` with `VaultSqlClient.Hooks`, `DbDataSource`. |
| Oracle | `AddVaultOracleDataSource(connectionString, [configureOptions])` | The provider, `VaultDbDataSource` over `OracleClientFactory` with `VaultOracle.Hooks`, `DbDataSource`. |
| Npgsql | `AddVaultNpgsqlDataSource(connectionString, [configureOptions], [configureDataSource])` | The provider, `VaultNpgsqlDataSource`, `DbDataSource`, and for a static role `NpgsqlDataSource`. |
| MySqlConnector | `AddVaultMySqlDataSource(connectionString, [configureOptions], [configureDataSource])` | The provider, `VaultMySqlDataSource`, `DbDataSource`. |

All are singletons. The provider uses the container's `TimeProvider` and `ILogger` when registered. Options set in the
delegate are applied through the options pattern, so they can also come from configuration:

```csharp
builder.Services.Configure<VaultDatabaseOptions>(builder.Configuration.GetSection(VaultDatabaseOptions.SectionName));
builder.Services.AddVaultOracleDataSource(builder.Configuration.GetConnectionString("orders")!);
```

```mermaid
flowchart TD
    Options["VaultDatabaseOptions"] --> Provider["VaultDatabaseCredentialProvider"]
    Provider --> VDS["Data source of the package"]
    VDS -->|"per login"| Pool["Driver data source and pool"]
    VDS --> DbDS["DbDataSource service"]
    Provider --> EF["EF Core interceptor"]
```

To use your own `HttpClient` (private CA, proxy), register your own `VaultDatabaseCredentialProvider` singleton first;
the packages keep it.

## Without dependency injection

```csharp
using var provider = new VaultDatabaseCredentialProvider(options, httpClient: null, TimeProvider.System, logger);

await using var sql = VaultSqlClient.CreateDataSource("Server=sql.internal;Database=orders", provider);
await using var oracle = VaultOracle.CreateDataSource("Data Source=ora.internal:1521/ORDERS", provider);
await using var pg = VaultNpgsqlDataSource.Create("Host=pg.internal;Database=orders", provider);
await using var mysql = VaultMySqlDataSource.Create("Server=mysql.internal;Database=orders", provider);
await using var any = VaultDbDataSource.Create(SomeClientFactory.Instance, "Server=db.internal", provider, hooks);
```

One provider serves one role; a data source does not dispose its provider.

## On a driver's own builder (static roles)

```csharp
await using var npgsql = new NpgsqlDataSourceBuilder("Host=pg.internal;Database=orders")
    .UseVaultCredentials(provider)
    .Build();

await using var mysql = new MySqlDataSourceBuilder("Server=mysql.internal;Database=orders")
    .UseVaultCredentials(provider, refreshInterval: TimeSpan.FromSeconds(5))
    .Build();
```

Both read the login once (blocking) to learn the user name. Npgsql then asks the provider for the password at each
physical open; MySqlConnector asks every `refreshInterval` through its periodic password provider. Both refuse a dynamic
role: a driver data source keeps one user name for its life, so a login whose user name changes needs the package's own
data source. Opens on these builders are not retried; on Npgsql the connect span still marks the login as rejected, so
the next open reads a fresh one.

## Steps

1. Registration adds the services; nothing talks to the vault yet.
2. The first connection reads the login and builds the driver data source for it.
3. A data source with a `configureDataSource` delegate runs it first, then sets the user name and password hooks.

## Failure modes

| Symptom | Cause |
| --- | --- |
| `ArgumentException: The vault database options are not usable` at the first resolve | Missing `Address`, `Role` or the chosen auth method's settings. The message lists each. |
| `InvalidOperationException: NpgsqlDataSource is registered for static roles only` | A dynamic role; resolve `DbDataSource` or `VaultNpgsqlDataSource`. |
| `NotSupportedException` from `UseVaultCredentials` | A dynamic role on a driver's builder; use the package's data source. |

---

<!-- nav -->
- Previous: [Choose a provider](choose-a-provider.md)
- [Documentation home](../README.md)
- Next: [Use EF Core](entity-framework-core.md)
