# Use a static role

_Step 11 of 16 in the [reading order](../README.md#reading-order)._

A static role is one database login whose password the vault rotates. The user name never changes; only the password
is read again.

## When it runs

At every connection open through a package data source or the EF Core interceptor (Npgsql and MySqlConnector ask only
when they open a physical connection), served from a cached password until it is due for a refresh.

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
    alt no login yet, or expired
        Provider->>Bao: GET database/static-creds/role
        Bao-->>Provider: username, password, ttl
        Provider-->>DS: login
    else past the refresh time
        Provider-->>DS: cached login, at once
        Provider->>Bao: GET database/static-creds/role, in the background
    else fresh
        Provider-->>DS: cached login
    end
    DS->>DB: authenticate
```

## Steps

1. The vault answers with the user name, the password and `ttl`, the seconds until its next rotation.
2. The login expires at the rotation plus `RotationGrace` (default 2 s; the vault rotates on a ticker, so a password due
   now may still be the old one for a moment). From then on a read waits for the vault.
3. It is refreshed in the background from `StaticRecheckInterval` (default 1 minute) when that comes first, so a
   rotation made by hand (`rotate-role`) is seen within a minute even without a rejection.
4. A rotation is logged at Information: `The vault rotated the password of the database login orders_app`.
5. Drivers that take the password from the connection string (SqlClient, Oracle, the generic path, EF Core) get a new
   pool for the new password; the old pool is cleared after `RetiredPoolDrainTime`. Npgsql and MySqlConnector keep
   their pool and use the new password for the next physical connection.
6. Connections already open are not affected by a rotation: databases check the password only when a connection
   authenticates.

## Options

| Option | Default | Effect |
| --- | --- | --- |
| `StaticRecheckInterval` | 1 minute | The longest a password is reused without asking the vault. |
| `RotationGrace` | 2 seconds | How long after the scheduled rotation the old password is still served. |
| `FailureRetryDelay` | 15 seconds | After a failed background refresh, how long before the next try. |
| `ServeHeldLoginWhileVaultUnavailable` | false | Keep the password past its rotation time while the vault cannot be reached. |

## Failure modes

- **The vault is down during a background refresh:** the cached password is kept until it expires, with a warning
  (`Refreshing the database login orders_app failed, keeping it until …`). Past expiry, opens fail with
  `VaultCredentialException` until the vault answers, unless `ServeHeldLoginWhileVaultUnavailable` is set: see
  [Ride out a vault outage](../troubleshooting.md#ride-out-a-vault-outage). If the vault goes down in the 1 to 2 seconds
  between a rotation and the next read, the held password is already the old one: the database refuses it and opens
  fail until the vault is back.
- **Rotated by hand before the recheck:** the database rejects the cached password; see
  [Recover from a rejected login](rejected-login.md).

---

<!-- nav -->
- Previous: [Sign in to the vault](sign-in.md)
- [Documentation home](../README.md)
- Next: [Use a dynamic role](dynamic-role.md)
