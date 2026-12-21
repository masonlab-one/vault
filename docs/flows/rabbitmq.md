# Use RabbitMQ

_Step 6 of 13 in the [reading order](../README.md#reading-order)._

`MasonLab.Vault.RabbitMQ` gives RabbitMQ.Client 7 the users of the vault's
[RabbitMQ secrets engine](https://developer.hashicorp.com/vault/docs/secrets/rabbitmq), on HashiCorp Vault and OpenBao
alike. RabbitMQ is not a database, so the package is not a `MasonLab.Vault.Database.*` package, but it builds on the
same core: the same sign-in methods, lease renewal, re-issue near the max TTL, `LoginRetirement` and options.

## What the engine does, and what RabbitMQ does with it

The engine has dynamic roles only: `GET rabbitmq/creds/<role>` creates a new RabbitMQ user (through the management
plugin's HTTP API) with the role's tags and virtual host permissions, under a lease. Renewing the lease keeps the user;
when the lease ends (its max TTL, or a revocation), the vault deletes the user.

Two facts decide the design. Both were checked against RabbitMQ 4 with HashiCorp Vault 2.2 and OpenBao 2.7:

- **RabbitMQ.Client asks for credentials only at a handshake.** `ConnectionFactory.CredentialsProvider` is read when a
  connection opens and when automatic recovery reconnects. RabbitMQ.Client 7 ignores `Credentials.ValidUntil`, and
  `IConnection.UpdateSecretAsync` only changes the secret of the same user (it is meant for OAuth 2 tokens), while the
  engine issues a new user per lease. An open connection keeps its user for its whole life.
- **RabbitMQ closes a deleted user's connections at once.** When the vault deletes the user (lease revoked or expired),
  every connection of that user is closed by the broker with `320 CONNECTION_FORCED - user '…' is deleted`. Channels
  and consumers on it stop; unacknowledged deliveries go back to their queues. A new connection with the deleted user
  is refused with `403 ACCESS_REFUSED` (`AuthenticationFailureException`, wrapped in `BrokerUnreachableException`).

So there is no draining after a revocation: the user must stay valid until its connection has been replaced, and the
lease is revoked only after that.

## Two ways in

| Type | Use it for | At a new user |
| --- | --- | --- |
| `VaultRabbitMQConnection` | Apps that own their connection: publishers, consumers, background services. | A new connection is opened with the new user, `ConnectionOpened` sets it up, the old one keeps running for `RetiredConnectionDrainTime`, then it is closed and its lease revoked. No gap. |
| `VaultRabbitMQCredentialsProvider` | A `ConnectionFactory` built elsewhere (another library, Aspire's client integration). | Nothing until the old user's lease ends: RabbitMQ then closes the connection and automatic recovery signs in with the new user. A gap of about `NetworkRecoveryInterval`. |

## Set up the holder

```csharp
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.RabbitMQ;

builder.Services.AddVaultRabbitMQ(
    "amqps://rabbit.internal:5671/orders", // no user name or password: they come from the vault
    options =>
    {
        options.Address = new Uri("https://vault.internal:8200");
        options.Role = "orders-app";                   // Mount defaults to rabbitmq, RoleKind to Dynamic
        options.AuthMethod = VaultAuthMethod.Kubernetes;
        options.KubernetesRole = "orders";
    },
    connection =>
    {
        connection.ConfigureFactory = factory => factory.ClientProvidedName = "orders-app";
        connection.ConnectionOpened = OrdersConsumer.StartAsync; // runs on every new user's connection
    });
```

`AddVaultRabbitMQ` registers one singleton, `VaultRabbitMQConnection`, over its own `VaultDatabaseCredentialProvider`.
It reads the `VaultDatabaseOptions` instance named `VaultRabbitMQ` (`VaultRabbitMQConnection.OptionsName`), so an app
can register a database login with `AddVault…DataSource` and a RabbitMQ user side by side. From configuration:

```csharp
builder.Services.Configure<VaultDatabaseOptions>(
    VaultRabbitMQConnection.OptionsName, builder.Configuration.GetSection("VaultRabbitMQ"));
builder.Services.AddVaultRabbitMQ(builder.Configuration.GetConnectionString("rabbit")!);
```

The defaults, `Mount = "rabbitmq"` and `RoleKind = Dynamic`, are applied before any configuration of that name, so a
`Mount` set in configuration wins. `IConnection` is not registered, on purpose: a singleton would never follow a new
user, and the container would dispose it. Without dependency injection, call `VaultRabbitMQConnection.Create(uri or
factory, provider, options, logger)`; the holder then does not dispose the provider.

## Use the connection

A connection read from `GetConnectionAsync` is a snapshot: it is closed after the drain time once the user changes.
Short work reads it each time, through `ExecuteAsync`:

```csharp
public sealed class OrderEvents(VaultRabbitMQConnection rabbit)
{
    public Task PublishAsync(ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
        rabbit.ExecuteAsync(
            async (connection, token) =>
            {
                await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
                await channel.BasicPublishAsync("orders", "created", body, token);
            },
            cancellationToken);
}
```

Long-lived channels and consumers go in `ConnectionOpened`. It runs on every connection the holder opens, before the
connection is handed out and before the old one starts draining, so consumers move to the new user without a gap:

```csharp
public static async Task StartAsync(IConnection connection, CancellationToken cancellationToken)
{
    var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
    var consumer = new AsyncEventingBasicConsumer(channel);
    consumer.ReceivedAsync += HandleAsync;
    await channel.BasicConsumeAsync("orders", autoAck: false, consumer, cancellationToken);
}
```

While the old connection drains, both connections consume from the queue, as competing consumers do. When it closes,
its unacknowledged deliveries are requeued and go to the new consumer.

| Member | What it does |
| --- | --- |
| `GetConnectionAsync()` | The current user's connection, opened at its first use or when the vault issued a new user. |
| `ExecuteAsync(operation, cancellationToken)` | Runs the operation and, when RabbitMQ refused or dropped the user, runs it once more on a fresh user's connection. |
| `IsAuthenticationFailure(exception)` | True for `AuthenticationFailureException`, or a connection closed with `320` because its user was deleted. |
| `DisposeAsync()` | Closes the connections and revokes their leases, so RabbitMQ deletes the users. |

`ExecuteAsync` may run the delegate twice: a publish whose connection was closed under it may still have reached the
broker. Use publisher confirms and idempotent consumers where a duplicate matters.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant K as Background refresh
    participant H as VaultRabbitMQConnection
    participant Provider as VaultDatabaseCredentialProvider
    participant Bao as Vault
    participant Old as Connection (user 1)
    participant New as Connection (user 2)
    participant MQ as RabbitMQ

    K->>Provider: read at the refresh time
    Provider->>Bao: renew the lease of user 1
    Bao-->>Provider: capped by the max TTL
    Provider->>Bao: rabbitmq/creds/role
    Bao->>MQ: create user 2
    Bao-->>Provider: user 2, new lease
    K->>H: user 2 is current
    H->>MQ: open a connection as user 2
    H->>New: ConnectionOpened (channels, consumers)
    Note over Old: keeps running for RetiredConnectionDrainTime
    H->>Old: close
    H->>Bao: revoke the lease of user 1
    Bao->>MQ: delete user 1
```

With `KeepLoginFresh` on (the default), the holder reads the login at each refresh time in the background, once its
first connection is open: the lease is renewed while it can be, and the next user's connection is opened before the old
lease ends, even in a service that only consumes and never asks for the connection. The core's `VaultLeaseKeeper` runs
that loop; a failed read is logged as event 18 (`Keeping the database login fresh failed`) and tried again after
`FailureRetryDelay`, while the open connection keeps its user.

## How a refused user is recognised

| Signal | When | What the holder does |
| --- | --- | --- |
| `AuthenticationFailureException` (`403 ACCESS_REFUSED`) at an open | The cached user was deleted (revoked by hand, or its lease ended while nothing read it). | Marks the login rejected, reads a fresh user and opens once more. A second refusal is thrown. |
| Connection closed with `320` and `user '…' is deleted` | The vault deleted the connection's user. | Marks the login rejected: the next read opens a connection with a fresh user. `ExecuteAsync` retries the operation on it. |
| `AuthenticationFailureException` in `ConnectionRecoveryErrorAsync` | Automatic recovery tried a deleted user. | Marks the login rejected: the next recovery attempt signs in with a fresh user. |

A `403` on a channel (`access to queue … refused`) is a missing permission, not a refused user, and is never retried. A
`320` for another reason (an operator closed the connection, the node shuts down) does not touch the login.

## The credentials provider on its own

```csharp
var vault = new VaultDatabaseCredentialProvider(new VaultDatabaseOptions
{
    Address = new Uri("https://vault.internal:8200"),
    Mount = "rabbitmq",
    Role = "orders-app",
    RoleKind = VaultRoleKind.Dynamic,
    AuthMethod = VaultAuthMethod.Kubernetes,
    KubernetesRole = "orders",
});
var credentials = new VaultRabbitMQCredentialsProvider(vault);
var factory = new ConnectionFactory
{
    Uri = new Uri("amqps://rabbit.internal:5671/orders"),
    CredentialsProvider = credentials,
};
var connection = await factory.CreateConnectionAsync();
credentials.Watch(connection);
```

- Every handshake gets the vault's current user, with `ValidUntil` set to the time left on its lease.
- After the first handshake it reads the login at each refresh time in the background (pass `keepLoginFresh: false` to
  turn that off, or run a `VaultLeaseKeeper` of your own), so the lease is renewed between handshakes and the next user
  is ready when the old lease ends.
- An open connection still keeps its user. At the old user's max TTL the vault deletes it, RabbitMQ closes the
  connection, and automatic recovery (on by default) reconnects with the new user and recovers channels, queues and
  consumers on the same `IConnection`. Expect a gap of about `NetworkRecoveryInterval` (5 s by default) at each max TTL;
  a long max TTL makes it rare.
- `Watch(connection)` marks the login rejected when the connection's user is deleted or a recovery is refused, so a
  lease revoked by hand does not leave recovery retrying a dead user.

### Aspire

`Aspire.RabbitMQ.Client` builds its `ConnectionFactory` itself and registers a single `IConnection`. Its
`configureConnectionFactory` callback has no service provider, so build the vault provider and the credentials provider
as above (outside the container, or in a holder you dispose at shutdown) and set them there:

```csharp
builder.AddRabbitMQClient("rabbit", configureConnectionFactory: factory => factory.CredentialsProvider = credentials);
```

The connection then behaves as described above: a gap at each max TTL, closed by automatic recovery. Call
`credentials.Watch(app.Services.GetRequiredService<IConnection>())` after the app is built. For no gap, use
`AddVaultRabbitMQ` instead of the Aspire integration. The package takes no dependency on Aspire.

## Vault set-up

```sh
vault secrets enable rabbitmq
vault write rabbitmq/config/connection \
    connection_uri="https://rabbit.internal:15671" username="vault-admin" password="…"
vault write rabbitmq/config/lease ttl=1h max_ttl=24h

# A user per lease, with permissions on the orders virtual host.
vault write rabbitmq/roles/orders-app \
    vhosts='{"orders": {"configure": "^orders\\.", "write": "^orders\\.", "read": "^orders\\."}}'
```

The engine needs the management plugin (`rabbitmq:4-management` image, or `rabbitmq-plugins enable
rabbitmq_management`), and its admin user needs the `administrator` tag to create and delete users. The lease settings
are per mount, not per role. The app's vault policy needs `read` on `rabbitmq/creds/orders-app` and `update` on
`sys/leases/renew` and `sys/leases/revoke`. OpenBao ships the same engine (`bao secrets enable rabbitmq`), with the same
paths.

## Limits

- One connection per user. A new user means a new TCP connection and a new handshake, and exclusive or auto-delete
  queues of the old connection go with it: declare them again in `ConnectionOpened`.
- Keep `RetiredConnectionDrainTime` shorter than the time a re-issued lease has left (a third of the max TTL with the
  default `RefreshRatio`): when the old user's lease ends, the vault deletes it and RabbitMQ closes the connection,
  drained or not.
- The holder takes over the `ConnectionFactory` it is given (it sets `CredentialsProvider` for each connection): do not
  share that factory.
- With `KeepLoginFresh` off and nothing reading the connection, a lease is renewed only at the next read; if it ends
  first, the vault deletes the user and the connection is closed.

---

<!-- nav -->
- Previous: [Use MongoDB](mongodb.md)
- [Documentation home](../README.md)
- Next: [Sign in to the vault](sign-in.md)
