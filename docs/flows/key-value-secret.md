# Use a key-value secret

_Step 12 of 15 in the [reading order](../README.md#reading-order)._

Some vaults cannot reach the database: another network, another team, or a managed database whose admin login the vault
may not hold. Then the database secrets engine cannot rotate anything, and the login is kept in a KV version 2 secret
instead. A person or a deploy changes the password in the database and writes a new version of the secret. With
`RoleKind = KeyValue` the packages read that secret, keep the password fresh and follow a change without a restart.

## When it runs

At every connection open through a package data source or the EF Core interceptor (Npgsql and MySqlConnector ask only
when they open a physical connection), served from a cached password until it is due for a recheck.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant App
    participant DS as Data source
    participant Provider as VaultDatabaseCredentialProvider
    participant Bao as Vault or OpenBao
    participant DB as Database

    App->>DS: OpenConnectionAsync
    DS->>Provider: current login
    alt no login yet
        Provider->>Bao: GET kv/data/orders/db
        Bao-->>Provider: data.data (username, password)
        Provider-->>DS: login
    else past the recheck interval
        Provider-->>DS: cached login, at once
        Provider->>Bao: GET kv/data/orders/db, in the background
    else fresh
        Provider-->>DS: cached login
    end
    DS->>DB: authenticate
    opt the database rejects the password
        DS->>Provider: Invalidate
        Provider->>Bao: GET kv/data/orders/db
    end
```

## Set it up

Write the login into a KV version 2 secret:

```shell
bao kv put -mount=kv orders/db username=orders_app password='…'
```

Give the app's policy `read` on the data path (KV v2 puts `data/` between the mount and the secret path):

```hcl
path "kv/data/orders/db" {
  capabilities = ["read"]
}
```

Then point the options at it. `Mount` is the KV mount, `Role` the secret's path inside it, without `data/`:

```csharp
services.AddVaultNpgsqlDataSource(connectionString, options =>
{
    options.Address = new Uri("https://vault.internal:8200");
    options.RoleKind = VaultRoleKind.KeyValue;
    options.Mount = "kv";
    options.Role = "orders/db";
    options.AuthMethod = VaultAuthMethod.AppRole;
    options.RoleId = roleId;
    options.SecretIdFile = "/run/secrets/vault-secret-id";
});
```

When the secret holds only the password, give the user name in the options instead:

```csharp
options.KeyValueUsername = "orders_app";
options.KeyValuePasswordKey = "db-password"; // when the key is not "password"
```

## Steps

1. The vault answers `GET {Mount}/data/{Role}` with the latest version of the secret. The password is the text value
   under `KeyValuePasswordKey` (default `password`). The user name is `KeyValueUsername` when set, else the text value
   under `KeyValueUsernameKey` (default `username`).
2. The login is refreshed in the background every `StaticRecheckInterval` (default 1 minute), so a new version of the
   secret is used within a minute even before the database rejects the old password. A change is logged at
   Information: `The vault rotated the password of the database login orders_app`.
3. The login never expires: `DatabaseCredentials.ExpiresAt` is `DateTimeOffset.MaxValue`. Nothing rotates it on a
   schedule, so a vault that is down keeps the last password in use, with a warning at each failed recheck.
4. When the database rejects the password, the next read goes to the vault at once (see
   [Recover from a rejected login](rejected-login.md)). Change the password in the database and the secret together:
   in either order, at most one open fails before the new password is read.
5. Drivers that take the password from the connection string get a new pool for a new password, as for a static role.
   Npgsql and MySqlConnector keep their pool. `NpgsqlDataSource` and `UseVaultCredentials` accept a key-value secret,
   since its user name is fixed.

## Options

| Option | Default | Effect |
| --- | --- | --- |
| `Mount` | `database` | Set it to the KV version 2 mount, such as `kv` or `secret`. |
| `Role` | required | The secret's path inside the mount, such as `orders/db`. |
| `KeyValueUsername` | none | A fixed user name, when the secret holds only the password. |
| `KeyValueUsernameKey` | `username` | The key of the user name in the secret, when `KeyValueUsername` is not set. |
| `KeyValuePasswordKey` | `password` | The key of the password in the secret. |
| `StaticRecheckInterval` | 1 minute | The longest a password is reused without asking the vault. |

## Failure modes

- **No secret at the path, a deleted or destroyed latest version, or a KV version 1 mount:** the read fails with
  `The vault holds no KV v2 secret at kv/data/orders/db …` (or an HTTP 404 from the vault). Write a new version, or
  check that the mount is version 2.
- **A key is missing or is not text:** the read fails with `The KV v2 secret at kv/data/orders/db has no text value
  under the password key 'password'`. The message names the key, never a value.
- **The vault is down:** the cached password stays in use, however long the vault is down.

---

<!-- nav -->
- Previous: [Use a dynamic role](dynamic-role.md)
- [Documentation home](../README.md)
- Next: [Recover from a rejected login](rejected-login.md)
