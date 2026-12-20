# Use EF Core

_Step 4 of 10 in the [reading order](../README.md#reading-order)._

`MasonLab.Vault.Database.EntityFrameworkCore` adds the vault's login to any EF Core relational provider through a
connection interceptor.

## Set up

```csharp
builder.Services.AddVaultDatabaseCredentials(options => { /* VaultDatabaseOptions */ });
builder.Services.AddDbContext<OrdersDb>((sp, o) => o
    .UseSqlServer("Server=sql.internal;Database=orders;Encrypt=True")
    .UseVaultCredentials(sp.GetRequiredService<VaultDatabaseCredentialProvider>(), VaultSqlClient.Hooks));
```

| EF Core provider | Hooks to pass |
| --- | --- |
| `UseSqlServer` | `VaultSqlClient.Hooks` |
| `UseNpgsql` | `VaultNpgsql.Hooks` (or skip the interceptor: `UseNpgsql(VaultNpgsqlDataSource)`) |
| `UseOracle` | `VaultOracle.Hooks` |
| `UseMySql` (Pomelo, on MySqlConnector) | `VaultMySqlConnector.Hooks` |
| `UseMySQL` (MySql.EntityFrameworkCore, on MySql.Data) | your own `IsAuthenticationFailure` (see [Choose a provider](choose-a-provider.md)) |
| any other | `DbDriverHooks.Default`, or leave them out |

`UseVaultCredentials` adds one `VaultCredentialsInterceptor` shared by every context that uses the same provider and
hooks, so the interceptor's state (the login in use, retirements) survives context creation.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant EF as EF Core
    participant I as VaultCredentialsInterceptor
    participant Provider as VaultDatabaseCredentialProvider
    participant Driver
    participant DB as Database

    EF->>I: ConnectionOpening (connection closed)
    I->>Provider: current login
    I->>Driver: write user name and password into the connection string
    I->>Driver: open
    Driver->>DB: authenticate
    alt rejected
        DB-->>I: rejected login
        I->>Provider: invalidate, read the vault again
        I->>Driver: write the fresh login, open once more
    end
    I-->>EF: suppressed: the connection is open
```

## Steps

1. Before EF Core opens a closed connection, the interceptor writes the current login into it with the driver's own
   connection string builder.
2. It opens the connection itself and returns a suppressed result, so EF Core does not open it again. This is what lets
   it retry once with a fresh login when the hooks recognise a rejected login.
3. When the login changes (a rotated password, a new dynamic login), the previous one is retired: after
   `RetiredPoolDrainTime` its pool is cleared with the hooks' `ClearPool` and a dynamic lease is revoked.
4. Each login has its own pool, as on the generic path.

## Limits

- A connection EF Core does not open (one you pass in already open) is left alone.
- A context configured with a `DbDataSource` instead of a connection string bypasses the connection string; with Npgsql
  pass `VaultNpgsqlDataSource` instead of the interceptor.
- Dispose of the interceptor (`DisposeAsync`) at shutdown to run pending retirements; otherwise replaced dynamic logins
  expire at their max TTL.

---

<!-- nav -->
- Previous: [Register a data source](register-data-source.md)
- [Documentation home](../README.md)
- Next: [Sign in to the vault](sign-in.md)
