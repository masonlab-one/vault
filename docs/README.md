# MasonLab.Vault.Database documentation

How the packages work, from first install to every flow inside them. New here? Go to
[Getting started](getting-started.md). The project [README](https://github.com/masonlab-one/vault#readme) has
the short pitch and quick reference. Using Python? The PyPI package `masonlab-vault-sqlalchemy` follows the same
flows: start at [Use Python and SQLAlchemy](flows/python-sqlalchemy.md). Using Node.js? The npm package
`@masonlab/vault` does the same for node-postgres and mysql2: start at [Use Node.js](flows/node.md).

## Reading order

New to the packages? Read [Getting started](getting-started.md) first. It walks the whole journey and links each step
to its flow page; every page ends with links to the previous and next page in this order.

| Step | Page | What it covers |
| --- | --- | --- |
| 1 | [Getting started](getting-started.md) | Start here: pick a package, set up the vault role, install, and a first connection with a vault login. |
| 2 | [Choose a provider](flows/choose-a-provider.md) | The generic path, the driver hooks, and what each provider package overrides. |
| 3 | [Register a data source](flows/register-data-source.md) | `Add…DataSource` for every package, and the data sources without dependency injection. |
| 4 | [Use EF Core](flows/entity-framework-core.md) | `UseVaultCredentials`: the connection interceptor for any EF Core relational provider. |
| 5 | [Use MongoDB](flows/mongodb.md) | `VaultMongoClient`: a `MongoClient` per login, retry on a rejected login, and the MongoDB EF Core provider. |
| 6 | [Use RabbitMQ](flows/rabbitmq.md) | `VaultRabbitMQConnection`: a connection per vault user from the RabbitMQ secrets engine, drained and revoked, and the credentials provider for any `ConnectionFactory`. |
| 7 | [Use Redis](flows/redis.md) | `VaultRedisConnection`: one StackExchange.Redis multiplexer for life, the login rewritten and re-authenticated in place, and a login Redis rejects read again. |
| 8 | [Use Python and SQLAlchemy](flows/python-sqlalchemy.md) | `masonlab-vault-sqlalchemy`: the same logins for SQLAlchemy engines, sync and asyncio. |
| 9 | [Use Node.js](flows/node.md) | `@masonlab/vault`: the same logins for node-postgres and mysql2 pools, and Prisma, Drizzle or Kysely on top of them. |
| 10 | [Sign in to the vault](flows/sign-in.md) | Token, AppRole and Kubernetes auth, and how the vault token is renewed. |
| 11 | [Use a static role](flows/static-role.md) | Reading a static role's password and following its rotations. |
| 12 | [Use a dynamic role](flows/dynamic-role.md) | Leases: renew, re-issue near the max TTL, one pool per login, drain, clear and revoke. |
| 13 | [Use a key-value secret](flows/key-value-secret.md) | A fixed login kept in a KV v2 secret, for a vault that cannot reach the database. |
| 14 | [Recover from a rejected login](flows/rejected-login.md) | What happens when the database refuses the login, driver by driver. |
| 15 | [API reference](reference.md) | Every public type and option, and the behaviour you can rely on. |
| 16 | [Troubleshooting and FAQ](troubleshooting.md) | Fixes for the errors people hit first, and answers to common questions. |

## Node.js reading order

`@masonlab/vault`, for node-postgres and mysql2 pools, has its own short path:

| Step | Page | What it covers |
| --- | --- | --- |
| 1 | [Getting started](node/getting-started.md) | Start here: set up the vault role, install, and a first query with a vault login. |
| 2 | [Use Node.js](flows/node.md) | `withVaultCredentials` step by step, the options, rejected logins and failure modes. |
| 3 | [Troubleshooting and FAQ](node/troubleshooting.md) | Fixes for the errors people hit first, and answers to common questions. |

## Python reading order

`masonlab-vault-sqlalchemy`, for SQLAlchemy engines, has its own short path:

| Step | Page | What it covers |
| --- | --- | --- |
| 1 | [Getting started](python/getting-started.md) | Start here: set up the vault role, install, and a first query with a vault login. |
| 2 | [Use Python and SQLAlchemy](flows/python-sqlalchemy.md) | `use_vault_credentials` step by step, the options and failure modes. |
| 3 | [Troubleshooting and FAQ](python/troubleshooting.md) | Fixes for the errors people hit first, and answers to common questions. |

## Terms

- **Vault:** HashiCorp Vault or OpenBao. Both serve the same HTTP API, and the packages work with either.
- **Database secrets engine:** the vault engine that manages database logins, mounted at `database/` by default.
- **RabbitMQ secrets engine:** the vault engine that creates a RabbitMQ user per lease, mounted at `rabbitmq/` by
  default. It has dynamic roles only.
- **Static role:** one fixed database login whose password the vault rotates on a schedule.
- **Dynamic role:** a role for which the vault creates a new database login for every lease and drops it when the lease
  ends.
- **Key-value secret:** a login kept in a KV version 2 secret (`RoleKind = KeyValue`). A person or a deploy changes the
  password; the vault never touches the database.
- **Lease:** a dynamic login's lifetime in the vault. It can be renewed up to the role's max TTL.
- **Login:** a user name and password pair (`DatabaseCredentials`).
- **Refresh time:** from then on, a read refreshes the login in the background and keeps serving the current one.
- **Expiry:** from then on, the login is not served; a read waits for a fresh one.
- **Generic path:** the core's `VaultDbDataSource` and the EF Core interceptor, which write the login into the
  connection string of any ADO.NET driver.
- **Driver hooks:** `DbDriverHooks`, what the generic path needs to know about a driver: connection string keys, how to
  recognise a rejected login, how to clear a pool.
- **Rejected login:** the database refused the user name and password, for example PostgreSQL's `28P01`, SQL Server's
  `18456`, MySQL's `1045`, Oracle's `ORA-01017`, MongoDB's `AuthenticationFailed` (18), RabbitMQ's `ACCESS_REFUSED`
  (403) or Redis's `WRONGPASS`.
