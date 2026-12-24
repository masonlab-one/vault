# Getting started

_Step 1 of 3 in the [Node.js reading order](../README.md#nodejs-reading-order)._

Start here for `@masonlab/vault`. This page takes one Node.js app from an empty vault to a node-postgres pool that signs
in with a vault login and keeps working when the vault rotates it. Each step links to the page that explains it in
depth.

## Requirements

- Node.js 22.17 or later.
- `pg` 8.13 or later (PostgreSQL), or `mysql2` 3.11 or later (MySQL, MariaDB). Prisma (with `@prisma/adapter-pg`),
  Drizzle and Kysely work on top of those pools.
- HashiCorp Vault or OpenBao with the database secrets engine, able to reach your database.
- A way for the app to sign in to the vault: a token, an AppRole, or Kubernetes service account auth.

Every release is tested against PostgreSQL 17 and 19 and MySQL 8.4 and 9.7, with OpenBao 2.7 and HashiCorp Vault 2.2.

## The journey

```mermaid
flowchart LR
    S1["1. Set up the vault role"] --> S2["2. Install"]
    S2 --> S3["3. Create the provider"]
    S3 --> S4["4. Wrap the pool"]
    S4 --> S5["5. Query"]
    S5 --> S6["6. Shut down"]
```

## 1. Set up the vault role

Commands use `vault`; with OpenBao, use `bao` instead. A PostgreSQL static role:

```bash
vault secrets enable database
vault write database/config/orders \
    plugin_name=postgresql-database-plugin \
    connection_url='postgresql://{{username}}:{{password}}@db.internal:5432/orders' \
    username=vault_admin password='…' allowed_roles='*'
vault write database/static-roles/orders-app db_name=orders username=orders_app rotation_period=24h
```

Or a dynamic role, which issues a new user per lease:

```bash
vault write database/roles/orders-app db_name=orders \
    creation_statements="CREATE ROLE \"{{name}}\" WITH LOGIN PASSWORD '{{password}}' VALID UNTIL '{{expiration}}'; GRANT SELECT ON orders TO \"{{name}}\";" \
    default_ttl=1h max_ttl=24h
```

For MySQL, use `mysql-database-plugin` and MySQL statements; the vault's own documentation lists them. The app's
policy needs `read` on the credentials path and, for dynamic roles, `update` on `sys/leases/renew` and
`sys/leases/revoke`:

```hcl
path "database/static-creds/orders-app" { capabilities = ["read"] }
path "database/creds/orders-app"        { capabilities = ["read"] }
path "sys/leases/renew"                 { capabilities = ["update"] }
path "sys/leases/revoke"                { capabilities = ["update"] }
```

## 2. Install

```bash
npm install @masonlab/vault pg
```

Use `mysql2` in place of `pg` for MySQL. The package has no other dependencies.

## 3. Create the provider

One provider per vault role. It signs in to the vault on first use and keeps the login fresh from then on:

```ts
import { VaultDatabaseCredentialProvider } from '@masonlab/vault';

const provider = new VaultDatabaseCredentialProvider({
  address: 'https://vault.internal:8200',
  role: 'orders-app',
  roleKind: 'static', // 'dynamic' for a dynamic role
  auth: { method: 'approle', roleId: process.env.VAULT_ROLE_ID, secretIdFile: '/run/secrets/orders-secret-id' },
});
```

`auth` also takes `{ method: 'token', token }` or `{ method: 'token', tokenFile }` (read again at every sign-in, for a
Vault Agent sink) and `{ method: 'kubernetes', role }`. See [Use Node.js](../flows/node.md#options) for every option.

## 4. Wrap the pool

Create the pool without a user name or password and hand it to `withVaultCredentials`:

```ts
import pg from 'pg';
import { withVaultCredentials } from '@masonlab/vault/pg';

const pool = withVaultCredentials(new pg.Pool({ host: 'db.internal', database: 'orders' }), provider);
```

For MySQL, import `withVaultCredentials` from `@masonlab/vault/mysql2` and pass a pool from `mysql2` or
`mysql2/promise`.

## 5. Query

Use the pool as usual. Every checkout signs in with the vault's current login:

```ts
const { rows } = await pool.query('SELECT current_user, count(*) AS orders FROM orders GROUP BY 1');
console.log(rows); // [ { current_user: 'orders_app', orders: '2' } ]
```

Prisma and Drizzle take the same pool:

```ts
const prisma = new PrismaClient({ adapter: new PrismaPg(pool) }); // @prisma/adapter-pg
const db = drizzle({ client: pool }); // drizzle-orm/node-postgres
```

## 6. Shut down

End the pool first, then close the provider. Closing revokes the dynamic leases it still holds:

```ts
await pool.end();
await provider.close();
```

When the vault rotates a static password, new connections use the new one and open connections stay. A dynamic role
gets a new user before the old one expires, and idle connections of the old user are closed at their next checkout.
If the database rejects a login anyway, the provider reads the vault again and retries the checkout once. The next
page, [Use Node.js](../flows/node.md), shows each of these steps.

---

<!-- nav -->
- [Documentation home](../README.md#nodejs-reading-order)
- Next: [Use Node.js](../flows/node.md)
