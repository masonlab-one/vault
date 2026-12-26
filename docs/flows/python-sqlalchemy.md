# Use Python and SQLAlchemy

_Step 8 of 16 in the [reading order](../README.md#reading-order)._

`masonlab-vault-sqlalchemy` brings the same behaviour to Python: SQLAlchemy 2 engines, synchronous and asyncio, sign
in with a login from the vault's database secrets engine and keep working when the vault rotates or replaces it. It
reads the same vault paths, uses the same option defaults and the same words as the .NET packages, so the pages after
this one apply to it too; the table at the end maps the option names.

## When it runs

At every new DBAPI connection of an engine you passed to `use_vault_credentials` (SQLAlchemy's `do_connect` event),
and at every pool checkout (the `checkout` event), which starts a background refresh when one is due and recycles a
pooled connection whose dynamic login was replaced.

## Install

```bash
pip install masonlab-vault-sqlalchemy            # or: uv add masonlab-vault-sqlalchemy
pip install "masonlab-vault-sqlalchemy[asyncio]"  # with create_async_engine (adds greenlet)
```

Python 3.11 or later, SQLAlchemy 2.0 or 2.1, and your database driver. It depends on SQLAlchemy and httpx only.

## Use

```python
from sqlalchemy import create_engine
from masonlab_vault_sqlalchemy import (
    AppRoleAuth, VaultDatabaseCredentialProvider, VaultDatabaseOptions, VaultRoleKind, use_vault_credentials,
)

options = VaultDatabaseOptions(
    address="https://vault.internal:8200",
    role="orders-app",
    role_kind=VaultRoleKind.DYNAMIC,  # or STATIC (the default)
    auth=AppRoleAuth(role_id="…", secret_id_file="/run/secrets/orders-secret-id"),
)
provider = VaultDatabaseCredentialProvider(options)
engine = use_vault_credentials(create_engine("postgresql+psycopg://db.internal/orders"), provider)
```

With asyncio, use `AsyncVaultDatabaseCredentialProvider` and `create_async_engine`; `use_vault_credentials` takes the
`AsyncEngine` as it is. The URL carries no user name or password. At shutdown, dispose the engine, then close the
provider (`close()` or `await aclose()`): that revokes the dynamic leases it still holds.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant App
    participant Pool as SQLAlchemy pool
    participant Hooks as use_vault_credentials
    participant Provider as Credential provider
    participant Bao as Vault or OpenBao
    participant DB as Database

    App->>Pool: engine.connect()
    Pool->>Hooks: do_connect
    Hooks->>Provider: get()
    Provider->>Bao: GET database/creds/role
    Bao-->>Provider: v-app-1, lease 1h
    Hooks->>DB: connect as v-app-1
    DB-->>App: connection, tagged with v-app-1
    Note over Provider: near the role's max TTL
    Provider->>Bao: PUT sys/leases/renew
    Bao-->>Provider: granted less than asked
    Provider->>Bao: GET database/creds/role
    Bao-->>Provider: v-app-2
    App->>Pool: engine.connect()
    Pool->>Hooks: checkout of a v-app-1 connection
    Hooks-->>Pool: DisconnectionError, login replaced
    Pool->>Hooks: do_connect
    Hooks->>DB: connect as v-app-2
    Note over Provider: after retired_pool_drain_time
    Provider->>Bao: PUT sys/leases/revoke (v-app-1)
```

## Steps

1. `do_connect` reads the provider's current login and passes it to the driver as `user` and `password` (`passwd`
   for mysqlclient; `credential_keys` overrides them). The pool entry remembers which login opened it.
2. If the database rejects the login, the provider invalidates it, reads a fresh one (a dynamic role issues a new user)
   and the connect is tried once more. A second rejection reaches the caller.
3. Static role: pooled connections stay open when the password rotates; only new connections use the new password.
4. Dynamic role: SQLAlchemy has one pool per engine, so the package does not build a pool per login as the .NET
   packages do. Instead, at checkout, a pooled connection whose user is no longer the current one, or whose lease has
   ended, is closed with `DisconnectionError` and the pool opens a new one with the current user. Connections already
   checked out keep working until they are returned.
5. When a dynamic user is replaced, its lease is revoked after `retired_pool_drain_time` (default 30 s), unless
   `revoke_retired_leases` is off.
6. With `keep_login_fresh`, a timer renews the lease (or reads the next login) at its refresh time even when the app
   opens no connections; otherwise that happens at the next connect or checkout.

## Sync and asyncio

| | `VaultDatabaseCredentialProvider` | `AsyncVaultDatabaseCredentialProvider` |
| --- | --- | --- |
| Engine | `create_engine` | `create_async_engine` |
| Vault client | `httpx.Client` | `httpx.AsyncClient` |
| Background refresh | a daemon thread | a task on the provider's event loop |
| Safe from | any thread | the one event loop that first read a login |

Both run the same refresh steps. `do_connect` is synchronous even in an async engine: SQLAlchemy runs it inside its
greenlet bridge, where the package awaits the async provider without blocking the event loop.

## Options

| Python | .NET | Default |
| --- | --- | --- |
| `address`, `role`, `mount`, `namespace` | `Address`, `Role`, `Mount`, `Namespace` | mount `database` |
| `role_kind` | `RoleKind` | `VaultRoleKind.STATIC` |
| `auth=TokenAuth(…)`, `AppRoleAuth(…)`, `KubernetesAuth(…)` | `AuthMethod` and its settings | required |
| `refresh_ratio` | `RefreshRatio` | 2/3 |
| `static_recheck_interval`, `rotation_grace` | `StaticRecheckInterval`, `RotationGrace` | 60 s, 2 s |
| `failure_retry_delay`, `invalidation_gap` | `FailureRetryDelay`, `InvalidationGap` | 15 s, 5 s |
| `retired_pool_drain_time`, `revoke_retired_leases` | `RetiredPoolDrainTime`, `RevokeRetiredLeases` | 30 s, true |
| `keep_login_fresh` | `KeepLoginFresh` (RabbitMQ) | false |
| `serve_held_login_while_vault_unavailable` | `ServeHeldLoginWhileVaultUnavailable` | false |
| `request_timeout`, `verify` | `RequestTimeout`, the `HttpClient` you pass | 10 s, true |

Durations are seconds. Pass `http_client=` for a proxy or a client certificate, and `clock=` (a `Clock`) in tests.

## Rejected logins

`is_authentication_failure` recognises SQLSTATE `28P01` and `28000` (asyncpg, psycopg errors that carry one), MySQL
error `1045` (PyMySQL, mysqlclient, aiomysql, asyncmy), SQL Server `18456`, and Oracle `ORA-01017`. libpq reports no
SQLSTATE when a connect fails, so for psycopg and psycopg2 the server's English message
`password authentication failed for user` is matched; with another `lc_messages`, pass your own predicate as
`use_vault_credentials(…, authentication_failure=…)`.

## Failure modes

- **A connection held longer than the lease:** as with .NET, the vault drops the user at lease end; most databases
  keep the open session, but it cannot sign in again. Keep `max_ttl` well above your longest transaction.
- **An async provider used from a second event loop:** `RuntimeError`. Create one provider per loop.
- **Other drivers:** psycopg, asyncpg, PyMySQL and aiomysql are tested against real databases. Others work when their
  `connect` takes the user name and password as keyword arguments (`credential_keys` names them); a dialect that builds
  a connection string instead, such as pyodbc with SQL Server, is untested.

---

<!-- nav -->
- Previous: [Use Redis](redis.md)
- [Documentation home](../README.md)
- Next: [Use Node.js](node.md)
