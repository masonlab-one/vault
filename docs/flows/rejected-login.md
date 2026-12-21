# Recover from a rejected login

_Step 12 of 14 in the [reading order](../README.md#reading-order)._

What happens when the database refuses the login: the cached password was rotated by hand, a dynamic lease was revoked
early, or the vault rotated before the cache noticed.

## How a rejection is recognised

| Path | Rejected when |
| --- | --- |
| Generic (`VaultDbDataSource`, EF Core interceptor with default hooks) | a `DbException` with SQLSTATE `28000` or `28P01` anywhere in the exception chain |
| Npgsql | `PostgresException` with SQLSTATE `28P01` (`invalid_password`, also sent for a login that no longer exists) or `28000` |
| SqlClient | `SqlException` with number `18456` (login failed) |
| MySqlConnector | `MySqlException` with error `1045` (`AccessDenied`) |
| Oracle | `OracleException` with number `1017` (`ORA-01017`) |
| MongoDB | `MongoAuthenticationException`, server error `18`, or error `13` with `requires authentication` (see [Use MongoDB](mongodb.md)) |
| RabbitMQ | `AuthenticationFailureException` (`403 ACCESS_REFUSED`), or a connection closed with `320` because its user was deleted (see [Use RabbitMQ](rabbitmq.md)) |
| Redis | `RedisConnectionException` with `AuthenticationFailure`, or `RedisServerException` of kind `NoAuth` or `WrongPass`, confirmed by a fresh sign-in (see [Use Redis](redis.md)) |
| Your own | `DbDriverHooks.IsAuthenticationFailure` |

## The signals

1. **Opening through a package data source** (`OpenConnection`, `OpenConnectionAsync`, or `DbDataSource` commands) or
   **through EF Core with the interceptor**: the package catches the exception, invalidates the login, reads a fresh one
   and opens once more. The caller sees a working connection.
2. **Npgsql only, any other open on a data source the package configured** (a plain `NpgsqlDataSource` from
   `UseVaultCredentials`, `CreateConnection().Open()`): the package listens to Npgsql's connection-open trace (activity
   source `Npgsql`, span `CONNECT …`) and invalidates the login when the span ends with status `28P01` on a data source
   it named. That open still fails; the next one reads a fresh login.
3. **MongoDB**: `VaultMongoClient.ExecuteAsync` works like signal 1, and every client it builds listens to the driver's
   connection and command failure events like signal 2. See [Use MongoDB](mongodb.md).
4. **RabbitMQ**: `VaultRabbitMQConnection` retries a refused open and `ExecuteAsync` like signal 1, and every
   connection it opens listens to its shutdown and recovery-error events like signal 2. See [Use RabbitMQ](rabbitmq.md).
5. **Redis**: `VaultRedisConnection` retries a rejected first connect and `ExecuteAsync` like signal 1. When its
   multiplexer stays disconnected after a failure, it signs in with the login on a second, short-lived multiplexer, and
   reads the login again only when Redis rejects it. See [Use Redis](redis.md).

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant App
    participant DS as Data source or interceptor
    participant Driver
    participant Provider as VaultDatabaseCredentialProvider
    participant Bao as Vault or OpenBao
    participant DB as Database

    App->>DS: OpenConnectionAsync
    DS->>Driver: open with the cached login
    Driver->>DB: authenticate
    DB-->>Driver: login rejected
    Driver-->>DS: driver exception
    DS->>Provider: invalidate, then current login
    Provider->>Bao: read again (a dynamic role issues a new login)
    Bao-->>Provider: fresh login
    DS->>Driver: open once more
    Driver->>DB: authenticate with the fresh login
    DB-->>App: connection
```

## Steps

1. An invalidated login expires at once, so the next read waits for the vault; for a dynamic role it issues a new login
   instead of renewing.
2. A login itself read after a rejection is not thrown away again within `InvalidationGap` (default 5 s), so a vault
   that keeps serving a wrong password costs one read per gap, not one per failed open.
3. Logged at Information: `The database rejected the password of the database login orders_app; reading the login
   from the vault again`.
4. Only one retry: if the fresh login is rejected too, the driver's exception reaches the caller.
5. Other failures (network, a missing database, a login without rights to the database) are never retried.

## Failure modes

- **Npgsql tracing switched off** (`ConfigureTracing(o => o.EnablePhysicalOpenTracing(false))` in your data source
  set-up): signal 2 is lost; signal 1 still works.
- **The vault keeps a wrong password** (someone changed it in the database directly): every open fails until the
  password is rotated through the vault (`rotate-role`).
- **A driver that sets no SQLSTATE** on the generic path (MySql.Data, for one): rejections are not recognised until you
  give `IsAuthenticationFailure`; see [Choose a provider](choose-a-provider.md).

---

<!-- nav -->
- Previous: [Use a key-value secret](key-value-secret.md)
- [Documentation home](../README.md)
- Next: [API reference](../reference.md)
