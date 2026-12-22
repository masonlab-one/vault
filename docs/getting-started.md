# Getting started

_Step 1 of 16 in the [reading order](README.md#reading-order)._

Start here. This page takes one app from an empty vault to a connection that uses a vault login and keeps working when
the vault rotates it. Each step links to the page that explains it in depth.

## Requirements

- .NET 10 or .NET 11, or Python 3.11 or later with SQLAlchemy 2 for `masonlab-vault-sqlalchemy`.
- A database the vault can issue logins for: PostgreSQL, SQL Server, MySQL or MariaDB, Oracle, MongoDB, or any other
  with a vault database plugin and an ADO.NET driver.
- HashiCorp Vault or OpenBao with the database secrets engine, able to reach your database. OpenBao ships no SQL Server,
  Oracle or MongoDB plugin; HashiCorp Vault ships SQL Server and MongoDB, and its Oracle plugin is a separate download.
- For RabbitMQ: RabbitMQ with the management plugin, and the vault's RabbitMQ secrets engine (Vault and OpenBao both
  ship it).
- For Redis: Redis 6 or later with ACLs, and StackExchange.Redis (Vault and OpenBao both ship the
  `redis-database-plugin`).
- A way for the app to sign in to the vault: a token, an AppRole, or Kubernetes service account auth.

Every release is tested against the oldest and newest supported database releases: PostgreSQL 17 and 19, SQL Server
2022 and 2025, MySQL 8.4 and 9.7, MongoDB 8 and 9, and Oracle AI Database 26ai Free, plus RabbitMQ 4 and Redis 8. The
vaults are OpenBao 2.7 and HashiCorp Vault 2.2.

## The journey

```mermaid
flowchart LR
    S1["1. Pick a package"] --> S2["2. Set up the vault role"]
    S2 --> S3["3. Install"]
    S3 --> S4["4. Register"]
    S4 --> S5["5. Connect"]
    S5 --> S6["6. Rotation and rejection"]
```

## 1. Pick a package

| Your driver | Package |
| --- | --- |
| Npgsql (PostgreSQL) | `MasonLab.Vault.Database.Npgsql` |
| Microsoft.Data.SqlClient (SQL Server, Azure SQL) | `MasonLab.Vault.Database.SqlClient` |
| MySqlConnector (MySQL, MariaDB) | `MasonLab.Vault.Database.MySqlConnector` |
| Oracle.ManagedDataAccess.Core | `MasonLab.Vault.Database.Oracle` |
| Any other ADO.NET driver | `MasonLab.Vault.Database` |
| EF Core, any relational provider | `MasonLab.Vault.Database.EntityFrameworkCore`, plus the driver's package for its hooks |
| MongoDB.Driver (MongoDB) | `MasonLab.Vault.Database.MongoDB` (see [Use MongoDB](flows/mongodb.md)) |
| MongoDB EF Core provider | `MasonLab.Vault.Database.MongoDB.EntityFrameworkCore` |
| RabbitMQ.Client (RabbitMQ secrets engine) | `MasonLab.Vault.RabbitMQ` (see [Use RabbitMQ](flows/rabbitmq.md)) |
| StackExchange.Redis (Redis) | `MasonLab.Vault.Redis` (see [Use Redis](flows/redis.md)) |
| Python, SQLAlchemy 2 (sync or asyncio) | `masonlab-vault-sqlalchemy` on PyPI (see [Use Python and SQLAlchemy](flows/python-sqlalchemy.md)) |

SQLite has no logins, so it needs none of them. See [Choose a provider](flows/choose-a-provider.md) for what each
package does on top of the generic path.

## 2. Set up the vault role

Commands use `vault`; with OpenBao, use `bao` instead. A SQL Server static role:

```bash
vault secrets enable database
vault write database/config/orders \
    plugin_name=mssql-database-plugin \
    connection_url='sqlserver://{{username}}:{{password}}@sql.internal:1433' \
    username=vault_admin password='…' allowed_roles='*'
vault write database/static-roles/orders-app db_name=orders username=orders_app rotation_period=24h
```

Or a dynamic role:

```bash
vault write database/roles/orders-app db_name=orders \
    creation_statements="CREATE LOGIN [{{name}}] WITH PASSWORD = '{{password}}'; USE orders; CREATE USER [{{name}}] FOR LOGIN [{{name}}]; ALTER ROLE db_datareader ADD MEMBER [{{name}}];" \
    default_ttl=1h max_ttl=24h
```

The plugin and statements differ per database (`postgresql-database-plugin`, `mysql-database-plugin`,
`oracle-database-plugin`); the vault's own documentation lists them. Redis uses `redis-database-plugin` with ACL rules
as its statements, set up in [Use Redis](flows/redis.md#vault-set-up). RabbitMQ uses its own engine, set up in
[Use RabbitMQ](flows/rabbitmq.md#vault-set-up). The app's policy needs `read` on the credentials path and, for
dynamic roles, `update` on `sys/leases/renew` and `sys/leases/revoke`:

```hcl
path "database/static-creds/orders-app" { capabilities = ["read"] }
path "database/creds/orders-app"        { capabilities = ["read"] }
path "sys/leases/renew"                 { capabilities = ["update"] }
path "sys/leases/revoke"                { capabilities = ["update"] }
```

## 3. Install

```bash
dotnet add package MasonLab.Vault.Database.SqlClient
```

## 4. Register

```csharp
using MasonLab.Vault.Database.Domain;
using MasonLab.Vault.Database.SqlClient;

builder.Services.AddVaultSqlClientDataSource("Server=sql.internal;Database=orders;Encrypt=True", options =>
{
    options.Address = new Uri("https://vault.internal:8200");
    options.Role = "orders-app";
    options.RoleKind = VaultRoleKind.Static;
    options.AuthMethod = VaultAuthMethod.AppRole;
    options.RoleId = builder.Configuration["Vault:RoleId"];
    options.SecretIdFile = "/run/secrets/orders-secret-id";
});
```

The connection string has no user name or password. See [Register a data source](flows/register-data-source.md) for the
other packages, and [Use EF Core](flows/entity-framework-core.md) for EF Core. Nothing to call to sign in: the first
connection signs in with the method you chose; see [Sign in to the vault](flows/sign-in.md).

## 5. Connect

Inject `DbDataSource` and open connections as usual:

```csharp
app.MapGet("/orders/count", async (DbDataSource db) =>
{
    await using var connection = await db.OpenConnectionAsync();
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT count(*) FROM orders";
    return (int)(await command.ExecuteScalarAsync())!;
});
```

## 6. Rotation and rejection

When the vault rotates a static role's password, the package reads it again shortly after; see
[Use a static role](flows/static-role.md). A dynamic role gets a new login and a new pool before the old one expires;
see [Use a dynamic role](flows/dynamic-role.md). If the database rejects a login anyway, the package reads the vault
again and retries the open once; see [Recover from a rejected login](flows/rejected-login.md).

---

<!-- nav -->
- [Documentation home](README.md)
- Next: [Choose a provider](flows/choose-a-provider.md)
