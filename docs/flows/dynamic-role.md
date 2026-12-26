# Use a dynamic role

_Step 12 of 16 in the [reading order](../README.md#reading-order)._

A dynamic role gives each lease its own database login, and the vault drops that login when the lease ends. The user
name changes with every new lease.

## Why a new pool per login

A driver's pool is keyed by its connection string, user name included, and a driver data source fixes the user name
when it is built (Npgsql's and MySqlConnector's password callbacks run after the user name has been sent). So every
package data source builds one driver data source per login and switches to a new one when the vault issues a new
login; the EF Core interceptor writes the new login into the connection string, which gives it a new pool too. A plain
driver data source (and `UseVaultCredentials` on a driver's builder) cannot follow a dynamic role.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant App
    participant VDS as Data source
    participant Provider as VaultDatabaseCredentialProvider
    participant Bao as Vault or OpenBao

    App->>VDS: OpenConnectionAsync
    VDS->>Provider: current login
    Provider->>Bao: GET database/creds/role
    Bao-->>Provider: v-app-1, lease 1h
    VDS->>VDS: build pool for v-app-1
    Note over Provider: at 2/3 of the lease
    Provider->>Bao: PUT sys/leases/renew (increment 1h)
    Bao-->>Provider: granted 1h, login kept
    Note over Provider: near the role's max TTL
    Provider->>Bao: PUT sys/leases/renew
    Bao-->>Provider: granted less than asked
    Provider->>Bao: GET database/creds/role
    Bao-->>Provider: v-app-2
    App->>VDS: OpenConnectionAsync
    VDS->>VDS: build pool for v-app-2, retire pool of v-app-1
    Note over VDS: after RetiredPoolDrainTime
    VDS->>VDS: clear and dispose the pool of v-app-1
    VDS->>Bao: PUT sys/leases/revoke (v-app-1)
```

## Steps

1. The first connection reads a login and builds a pool for it.
2. The login's refresh time is `RefreshRatio` (default 2/3) of the time to its expiry; its expiry is the lease end, or
   the end of the token that created it if that comes first.
3. Past the refresh time, a read returns the current login at once and renews the lease in the background, asking for
   the lease's own duration again.
4. If the vault grants less than asked (the role's `max_ttl` caps it), refuses the renewal, or the token was replaced,
   the provider issues a new login while the old one still works.
5. The next connection sees the new user name: a new pool is built and the old one is retired. Connections already
   handed out keep working.
6. After `RetiredPoolDrainTime` (default 30 s) the old pool is cleared (the hooks' `ClearPool`) and disposed and, with
   `RevokeRetiredLeases` (default on), its lease is revoked so the vault drops the login at once instead of at its max
   TTL. `LoginRetirement` does this for every data source and the EF Core interceptor.
7. Disposing a data source asynchronously disposes every pool and revokes their leases; disposing the EF Core
   interceptor runs pending retirements.

## Options

| Option | Default | Effect |
| --- | --- | --- |
| `RefreshRatio` | 2/3 | Share of the remaining lease after which it is renewed or replaced. |
| `RetiredPoolDrainTime` | 30 seconds | How long a replaced pool keeps serving before it is disposed. |
| `RevokeRetiredLeases` | true | Revoke a replaced login's lease after the drain. Needs `update` on `sys/leases/revoke`. |
| `ServeHeldLoginWhileVaultUnavailable` | false | Keep the login past its lease end while the vault cannot be reached. |

## Failure modes

- **A connection held longer than the lease:** the vault drops the login at lease end; most databases keep sessions
  that are already open (SQL Server's revocation ends them), but the login cannot open new ones. Keep `max_ttl` well
  above your longest connection.
- **The vault is down when the lease ends:** opens fail with `VaultCredentialException` until the vault answers. With
  `ServeHeldLoginWhileVaultUnavailable` the held user keeps being used, since the vault is not there to drop it: see
  [Ride out a vault outage](../troubleshooting.md#ride-out-a-vault-outage).
- **Revocation denied (403):** logged as a warning; the login expires at its max TTL instead.
- **The lease was revoked early** (by an operator, or the token expired): see
  [Recover from a rejected login](rejected-login.md).

---

<!-- nav -->
- Previous: [Use a static role](static-role.md)
- [Documentation home](../README.md)
- Next: [Use a key-value secret](key-value-secret.md)
