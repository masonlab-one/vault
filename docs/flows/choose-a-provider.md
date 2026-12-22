# Choose a provider

_Step 2 of 16 in the [reading order](../README.md#reading-order)._

The core works with any ADO.NET driver through one generic path. Provider packages override parts of it with what
their driver does better. This page shows both and how they fit.

## The generic path

`VaultDbDataSource` (and the EF Core interceptor, which shares its rules) needs four things from a driver, collected in
`DbDriverHooks`:

| Hook | Default | Used for |
| --- | --- | --- |
| `UsernameKey`, `PasswordKey` | `User ID`, `Password` | Writing the login into the connection string with the driver's own `DbConnectionStringBuilder`, so its synonyms (`UID`, `Username`, `User Id`) are understood. |
| `IsAuthenticationFailure` | SQLSTATE `28000` or `28P01` anywhere in the exception chain | Deciding that an open failed because the database rejected the login, so the login is read again and the open retried once. |
| `ClearPool` | none | Emptying a replaced login's pool once its drain time is over. |

```mermaid
flowchart TD
    Open["OpenConnectionAsync"] --> Login["Current login from the provider"]
    Login --> Pool{"Pool for this login?"}
    Pool -->|"no"| Build["factory.CreateDataSource(connection string with the login)"]
    Build --> Retire["Retire the previous pool: drain, ClearPool, revoke a dynamic lease"]
    Pool -->|"yes"| Try["Open"]
    Retire --> Try
    Try -->|"IsAuthenticationFailure"| Again["Invalidate, read the vault, open once more"]
    Try -->|"ok"| Done["Connection"]
    Again --> Done
```

Because the password is part of the connection string, each login (user name and password) gets its own pool. A
static role's rotation therefore builds a new pool too; connections already open keep working, and the old pool is
cleared after the drain time.

## What each provider package overrides

| Package | Pool per | Rejected login | Pool clearing | Extra |
| --- | --- | --- | --- | --- |
| Core, generic (`VaultDbDataSource`) | login | SQLSTATE `28000`/`28P01` | none | Works with any `DbProviderFactory`. |
| Npgsql (`VaultNpgsqlDataSource`) | user name | `PostgresException` `28P01`/`28000` | the pool is disposed | Npgsql's password provider asks for the password at each physical open, so a static role keeps one pool for life. Npgsql's connect span marks a rejected login even on opens the package does not make (EF Core, a plain `NpgsqlDataSource`). `UseVaultCredentials` on `NpgsqlDataSourceBuilder`. |
| SqlClient (`VaultSqlClient`) | login | `SqlException` number `18456` | `SqlConnection.ClearPool` | Presets for the generic path: `Hooks` and `CreateDataSource`. |
| MySqlConnector (`VaultMySqlDataSource`) | user name | `MySqlException` `1045` (`AccessDenied`) | `MySqlConnection.ClearPoolAsync` | `ProvidePasswordCallback` asks for the password at each physical open. `UseVaultCredentials` on `MySqlDataSourceBuilder` (periodic password provider). |
| Oracle (`VaultOracle`) | login | `OracleException` number `1017` (`ORA-01017`) | `OracleConnection.ClearPool` | Presets for the generic path: `Hooks` and `CreateDataSource`. |

Each package's `Hooks` also plugs into the EF Core interceptor, so EF Core gets the same error codes and pool clearing.

## MongoDB

MongoDB has no ADO.NET driver, so it does not use the generic path. `MasonLab.Vault.Database.MongoDB` builds on the
same core (the credential provider and `LoginRetirement`) with `VaultMongoClient`, which holds one `MongoClient` per
login, because the MongoDB driver fixes a client's credential when the client is built. A rejected login is
`MongoAuthenticationException`, server error `18`, or error `13` saying the command `requires authentication` (the
user was dropped). `MasonLab.Vault.Database.MongoDB.EntityFrameworkCore` wires the MongoDB EF Core provider to it. See
[Use MongoDB](mongodb.md).

```mermaid
flowchart LR
    Core["MasonLab.Vault.Database: provider, VaultDataSource, VaultDbDataSource, DbDriverHooks"]
    Ef["EntityFrameworkCore: VaultCredentialsInterceptor"] --> Core
    Npgsql["Npgsql: VaultNpgsqlDataSource"] --> Core
    MySql["MySqlConnector: VaultMySqlDataSource"] --> Core
    Sql["SqlClient: Hooks preset"] --> Core
    Ora["Oracle: Hooks preset"] --> Core
    Mongo["MongoDB: VaultMongoClient"] --> Core
    MongoEf["MongoDB.EntityFrameworkCore: UseVaultMongoDB"] --> Mongo
    Rabbit["MasonLab.Vault.RabbitMQ: VaultRabbitMQConnection"] --> Core
    Redis["MasonLab.Vault.Redis: VaultRedisConnection"] --> Core
```

## RabbitMQ

`MasonLab.Vault.RabbitMQ` reads users from the vault's RabbitMQ secrets engine, not the database secrets engine, so it
is named apart from the database packages; it builds on the same core all the same. `VaultRabbitMQConnection` holds one
RabbitMQ connection per vault user, because RabbitMQ.Client asks for credentials only when a connection opens and the
engine issues a new user per lease. A refused user is `AuthenticationFailureException` (`403 ACCESS_REFUSED`), or a
connection closed with `320` because its user was deleted. `VaultRabbitMQCredentialsProvider` plugs the vault into any
`ConnectionFactory`. See [Use RabbitMQ](rabbitmq.md).

## Redis

Redis is not a SQL database either. `MasonLab.Vault.Redis` reads ACL users from the database secrets engine's
`redis-database-plugin` and builds on the same core. It is named apart from the `MasonLab.Vault.Database.*` packages
because a Redis user is not a database login to most readers, but it uses the same `VaultDatabaseOptions`.
`VaultRedisConnection` keeps one StackExchange.Redis multiplexer for its whole life: the login is written into the
multiplexer's configuration, a new dynamic user is signed in on the open connections in place (`AUTH`), and a login
Redis rejects on reconnect (`WRONGPASS`) is read again. See [Use Redis](redis.md).

## A driver without a package

Pass its factory and your own hooks to `VaultDbDataSource.Create` or `AddVaultDbDataSource`. Drivers that set no
SQLSTATE on a rejected login need their own test. MySql.Data, for example:

```csharp
var hooks = DbDriverHooks.Default with
{
    IsAuthenticationFailure = exception =>
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is MySql.Data.MySqlClient.MySqlException { Number: 1045 })
            {
                return true;
            }
        }

        return false;
    },
    ClearPool = connection => MySql.Data.MySqlClient.MySqlConnection.ClearPool((MySql.Data.MySqlClient.MySqlConnection)connection),
};
```

## SQLite

SQLite has no database logins: a file is opened, nobody signs in, and no vault plugin exists for it. There is nothing to
rotate, so there is no SQLite package.

## Write your own data source

Derive from `VaultDataSource` when a driver can do better than a connection string per login (a password callback, a
token provider). Override `CreateLoginDataSource` and `IsAuthenticationFailure`; set `PasswordInConnectionString` to
false when the driver asks for the password itself; override `CreateLoginConnection`, `OpenLoginConnection` and
`RetireLoginDataSourceAsync` to set per-connection hooks or clear the pool. Pooling per login, retirement, revocation
and the one retry come from the base class.

---

<!-- nav -->
- Previous: [Getting started](../getting-started.md)
- [Documentation home](../README.md)
- Next: [Register a data source](register-data-source.md)
