<p align="center"><img src="https://raw.githubusercontent.com/masonlab-one/vault/main/assets/logo.png" alt="MasonLab" width="96"></p>

# @masonlab/vault

[![CI](https://github.com/masonlab-one/vault/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/masonlab-one/vault/actions/workflows/ci.yml)
[![npm](https://img.shields.io/npm/v/@masonlab/vault?label=npm)](https://www.npmjs.com/package/@masonlab/vault)
[![Node.js](https://img.shields.io/badge/node-%3E%3D22.17-339933)](https://nodejs.org/)
[![License: MIT OR Apache-2.0](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](https://github.com/masonlab-one/vault/tree/main/node#licence)
[![Docs](https://img.shields.io/badge/docs-docs.masonlab.one-2563EB)](https://docs.masonlab.one/packages/vault/)

Rotating database logins for Node.js, straight from the
[HashiCorp Vault](https://developer.hashicorp.com/vault/docs/secrets/databases) or
[OpenBao](https://openbao.org/docs/secrets/databases/) database secrets engine, for node-postgres and mysql2 pools, and
so for Prisma, Drizzle and Kysely on top of them. The Node.js sibling of the
[MasonLab.Vault.Database](https://github.com/masonlab-one/vault#readme) .NET packages and the
[masonlab-vault-sqlalchemy](https://pypi.org/project/masonlab-vault-sqlalchemy/) Python package, with the same
behaviour and option defaults.

Read the password once at start-up and the app breaks at the first rotation; read it on every connection and the vault
takes the load of your pool. This package keeps up for you:

- **Static roles** (`GET {mount}/static-creds/{role}`): the password is cached until a little after the vault's next
  rotation (and at most a minute), and read again in the background. Pooled connections stay open.
- **Dynamic roles** (`GET {mount}/creds/{role}`): the lease is renewed before it ends; when the role's max TTL caps it,
  a new user is issued while the old one still works. New connections sign in as the new user, idle connections of the
  old user are closed when next checked out, and the old lease is revoked after a drain time.
- **A rejected login** (PostgreSQL `28P01`, MySQL `1045`) makes the provider read the login again, and the checkout is
  retried once.
- **Token, AppRole and Kubernetes** auth, with the vault token renewed before it expires.
- No runtime dependencies (the built-in `fetch`), timers that never keep the process alive, and logs that never hold a
  password, token or secret ID.

## Install

```bash
npm install @masonlab/vault pg       # node-postgres, Prisma, Drizzle, Kysely
npm install @masonlab/vault mysql2   # mysql2
```

Node.js 22.17 or later, and `pg` 8.13 or later or `mysql2` 3.11 or later.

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

// At shutdown: end the pool, then close the provider (revokes the dynamic leases it still holds).
await pool.end();
await provider.close();
```

Prisma and Drizzle take the same pool:

```ts
import { PrismaPg } from '@prisma/adapter-pg';
const prisma = new PrismaClient({ adapter: new PrismaPg(pool) });

import { drizzle } from 'drizzle-orm/node-postgres';
const db = drizzle({ client: pool });
```

MySQL:

```ts
import mysql from 'mysql2/promise';
import { withVaultCredentials } from '@masonlab/vault/mysql2';

const pool = withVaultCredentials(mysql.createPool({ host: 'db.internal', database: 'orders', ssl: {} }), provider);
const [rows] = await pool.query('SELECT CURRENT_USER()');
```

Users the vault creates on MySQL 8.4 and later sign in with `caching_sha2_password`; without TLS that needs the
server's RSA key, which recent mysql2 releases only fetch with `allowPublicKeyRetrieval: true`.

## Options

| Option                                                         | Default               | Meaning                                                                                                                                   |
| -------------------------------------------------------------- | --------------------- | ----------------------------------------------------------------------------------------------------------------------------------------- |
| `address`, `role`                                              | required              | The vault and the database role.                                                                                                          |
| `auth`                                                         | required              | `{ method: 'token', token \| tokenFile }`, `{ method: 'approle', roleId, secretId \| secretIdFile }` or `{ method: 'kubernetes', role }`. |
| `roleKind`                                                     | `'static'`            | `'static'` or `'dynamic'`.                                                                                                                |
| `mount`, `namespace`                                           | `database`, none      | The secrets engine mount and the vault namespace.                                                                                         |
| `refreshRatio`                                                 | 2/3                   | Share of a lease or token TTL after which it is renewed.                                                                                  |
| `staticRecheckIntervalMs`, `rotationGraceMs`                   | 60 000, 2 000         | How often a static password is re-read, and how long after a rotation.                                                                    |
| `retiredPoolDrainTimeMs`, `revokeRetiredLeases`                | 30 000, true          | How long a replaced dynamic user keeps working before its lease is revoked.                                                               |
| `keepLoginFresh`                                               | false                 | Renew in the background even with no database traffic.                                                                                    |
| `failureRetryDelayMs`, `invalidationGapMs`, `requestTimeoutMs` | 15 000, 5 000, 10 000 | Retry pacing and the vault request timeout.                                                                                               |
| `serveHeldLoginWhileVaultUnavailable`                          | false                 | Keep using the held login past its end while the vault cannot be reached or is sealed.                                                    |

The second constructor argument takes `fetch` (undici's, for a custom CA or proxy agent), `clock` (for tests) and
`logger` (`console`, pino, winston).

## Documentation

How it works, step by step, on [docs.masonlab.one](https://docs.masonlab.one/packages/vault/), starting with
[Use Node.js](https://github.com/masonlab-one/vault/blob/main/docs/flows/node.md). Changes are in the
[changelog](https://github.com/masonlab-one/vault/blob/main/node/CHANGELOG.md).

## Licence

Licensed under either of [MIT](https://github.com/masonlab-one/vault/blob/main/LICENSE-MIT) or
[Apache-2.0](https://github.com/masonlab-one/vault/blob/main/LICENSE-APACHE), at your option.
