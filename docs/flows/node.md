# Use Node.js

_Step 9 of 16 in the [reading order](../README.md#reading-order)._

`@masonlab/vault` brings the same behaviour to Node.js: node-postgres (`pg`) and `mysql2` pools sign in with a login
from the vault's database secrets engine and keep working when the vault rotates or replaces it. Prisma (with
`@prisma/adapter-pg`), Drizzle and Kysely run on those pools, so they get it too. It reads the same vault paths and uses
the same option defaults as the .NET and Python packages, so the pages after this one apply to it too; the table at
the end maps the option names.

## When it runs

At every checkout of a pool you passed to `withVaultCredentials`: `pool.query`, `pool.connect` (pg),
`pool.getConnection`, `pool.query` and `pool.execute` (mysql2), and every library that uses those. A checkout starts a
background refresh when one is due and closes a pooled connection whose dynamic login was replaced.

## Install

```bash
npm install @masonlab/vault pg       # node-postgres
npm install @masonlab/vault mysql2   # mysql2
```

Node.js 22.17 or later. `pg` 8.13 or later and `mysql2` 3.11 or later are optional peer dependencies: install the one
you use. The package has no other dependencies; it talks to the vault with the built-in `fetch`.

## Use

```ts
import pg from 'pg';
import { VaultDatabaseCredentialProvider } from '@masonlab/vault';
import { withVaultCredentials } from '@masonlab/vault/pg';

const provider = new VaultDatabaseCredentialProvider({
  address: 'https://vault.internal:8200',
  role: 'orders-app',
  roleKind: 'dynamic', // or 'static' (the default)
  auth: { method: 'approle', roleId: '…', secretIdFile: '/run/secrets/orders-secret-id' },
});

// No user or password in the pool config: they come from the vault.
const pool = withVaultCredentials(new pg.Pool({ host: 'db.internal', database: 'orders' }), provider);
const { rows } = await pool.query('SELECT current_user');

// Prisma 7: new PrismaClient({ adapter: new PrismaPg(pool) })
// Drizzle:  drizzle({ client: pool })
```

For MySQL, import `withVaultCredentials` from `@masonlab/vault/mysql2` and pass a pool from `mysql2` or
`mysql2/promise`. At shutdown, end the pools, then `await provider.close()`: that revokes the dynamic leases it still
holds.

## Flow

```mermaid
sequenceDiagram
    autonumber
    participant App
    participant Hook as withVaultCredentials
    participant Provider as Credential provider
    participant Bao as Vault or OpenBao
    participant Pool as pg or mysql2 pool
    participant DB as Database

    App->>Hook: pool.query(...)
    Hook->>Provider: get()
    Provider->>Bao: GET database/creds/role
    Bao-->>Provider: v-app-1, lease 1h
    Hook->>Pool: user and password = v-app-1, check out
    Pool->>DB: connect as v-app-1
    DB-->>App: rows
    Note over Provider: near the role's max TTL
    Provider->>Bao: PUT sys/leases/renew
    Bao-->>Provider: granted less than asked
    Provider->>Bao: GET database/creds/role
    Bao-->>Provider: v-app-2
    App->>Hook: pool.query(...)
    Hook->>Pool: user and password = v-app-2, check out
    Pool-->>Hook: idle connection of v-app-1
    Hook->>Pool: close it, check out again
    Pool->>DB: connect as v-app-2
    Note over Provider: after retiredPoolDrainTimeMs
    Provider->>Bao: PUT sys/leases/revoke (v-app-1)
```

## Steps

1. Before each checkout the hook reads the provider's current login and writes it into the pool's `user` and
   `password`, so every new connection signs in with it. The password stays out of logs, as the pools do themselves.
2. If the database rejects the login (`28P01` for PostgreSQL, `1045` for MySQL), the provider invalidates it, reads a
   fresh one (a dynamic role issues a new user) and the checkout is tried once more. A second rejection reaches the
   caller.
3. Static role: pooled connections stay open when the password rotates; only new connections use the new password.
4. Dynamic role: a pool has one set of settings, so the package does not build a pool per login as the .NET packages
   do. Instead, at checkout, an idle connection whose user is no longer the current one is closed and another one is
   taken. Connections already checked out keep working until they are released.
5. When a dynamic user is replaced, its lease is revoked after `retiredPoolDrainTimeMs` (default 30 s), unless
   `revokeRetiredLeases` is false.
6. With `keepLoginFresh`, a timer renews the lease (or reads the next login) at its refresh time even when the app
   opens no connections; otherwise that happens at the next checkout. Timers never keep the process alive.

## Options

| Node.js | .NET | Default |
| --- | --- | --- |
| `address`, `role`, `mount`, `namespace` | `Address`, `Role`, `Mount`, `Namespace` | mount `database` |
| `roleKind` | `RoleKind` | `'static'` |
| `auth: { method: 'token' \| 'approle' \| 'kubernetes', … }` | `AuthMethod` and its settings | required |
| `refreshRatio` | `RefreshRatio` | 2/3 |
| `staticRecheckIntervalMs`, `rotationGraceMs` | `StaticRecheckInterval`, `RotationGrace` | 60 000, 2 000 |
| `failureRetryDelayMs`, `invalidationGapMs` | `FailureRetryDelay`, `InvalidationGap` | 15 000, 5 000 |
| `retiredPoolDrainTimeMs`, `revokeRetiredLeases` | `RetiredPoolDrainTime`, `RevokeRetiredLeases` | 30 000, true |
| `keepLoginFresh` | `KeepLoginFresh` (RabbitMQ) | false |
| `serveHeldLoginWhileVaultUnavailable` | `ServeHeldLoginWhileVaultUnavailable` | false |
| `requestTimeoutMs` | `RequestTimeout` | 10 000 |

Durations are milliseconds. The second constructor argument takes a `fetch` (undici's, for a custom CA, client
certificate or proxy agent), a `clock` for tests and a `logger` (`console`, pino or winston); nothing is logged without
one.

## Rejected logins

`isAuthenticationFailure` recognises SQLSTATE `28P01` and `28000` (pg), MySQL and MariaDB error `1045` (mysql2), SQL
Server `18456` and Oracle `ORA-01017`, also when wrapped in an error's `cause` or an `AggregateError`. Pass your own as
`withVaultCredentials(pool, provider, { isAuthenticationFailure })`.

## Failure modes

- **MySQL 8.4 and later without TLS:** users the vault creates sign in with `caching_sha2_password`, which needs the
  server's RSA key on a connection without TLS. Recent mysql2 releases refuse to fetch it unless asked: connect over
  TLS (`ssl`), give the key (`serverPublicKey`), or set `allowPublicKeyRetrieval: true` on a trusted network.
- **A connection held longer than the lease:** the vault drops the user at lease end; most databases keep the open
  session, but it cannot sign in again. Keep `max_ttl` well above your longest transaction.
- **A pool with `user` or `password` in its config:** the hook overwrites them at every checkout. Leave them out.
- **CommonJS:** the package is ESM. Node.js 22.17 and later load it with `require()` too.

---

<!-- nav -->
- Previous: [Use Python and SQLAlchemy](python-sqlalchemy.md)
- [Documentation home](../README.md)
- Next: [Sign in to the vault](sign-in.md)
