# Getting started

_Step 1 of 3 in the [Python reading order](../README.md#python-reading-order)._

Start here for `masonlab-vault-sqlalchemy`. This page takes one Python app from an empty vault to a SQLAlchemy engine
that signs in with a vault login and keeps working when the vault rotates it. Each step links to the page that explains
it in depth.

## Requirements

- Python 3.11 or later, and SQLAlchemy 2.0 or 2.1.
- Your database driver: psycopg 3 or asyncpg (PostgreSQL), PyMySQL or aiomysql (MySQL, MariaDB). Other drivers that
  take `user` and `password` arguments work the same way.
- HashiCorp Vault or OpenBao with the database secrets engine, able to reach your database.
- A way for the app to sign in to the vault: a token, an AppRole, or Kubernetes service account auth.

Every release is tested against PostgreSQL 17 and 19 and MySQL 8.4 and 9.7, with OpenBao 2.7 and HashiCorp Vault 2.2.

## The journey

```mermaid
flowchart LR
    S1["1. Set up the vault role"] --> S2["2. Install"]
    S2 --> S3["3. Create the provider"]
    S3 --> S4["4. Hook the engine"]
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
pip install masonlab-vault-sqlalchemy "psycopg[binary]"
```

For `create_async_engine`, install the `asyncio` extra and an async driver:
`pip install "masonlab-vault-sqlalchemy[asyncio]" asyncpg`. The package depends on SQLAlchemy and httpx only.

## 3. Create the provider

One provider per vault role. It signs in to the vault on first use and keeps the login fresh from then on:

```python
from masonlab_vault_sqlalchemy import (
    AppRoleAuth,
    VaultDatabaseCredentialProvider,
    VaultDatabaseOptions,
    VaultRoleKind,
)

options = VaultDatabaseOptions(
    address="https://vault.internal:8200",
    role="orders-app",
    role_kind=VaultRoleKind.STATIC,  # VaultRoleKind.DYNAMIC for a dynamic role
    auth=AppRoleAuth(role_id="…", secret_id_file="/run/secrets/orders-secret-id"),
)
provider = VaultDatabaseCredentialProvider(options)
```

`auth` also takes `TokenAuth(token=…)` or `TokenAuth(token_file=…)` (read again at every sign-in, for a Vault Agent
sink) and `KubernetesAuth(role=…)`. See [Use Python and SQLAlchemy](../flows/python-sqlalchemy.md) for every option.

## 4. Hook the engine

Create the engine with no user name or password in the URL and hand it to `use_vault_credentials`:

```python
from sqlalchemy import create_engine
from masonlab_vault_sqlalchemy import use_vault_credentials

engine = use_vault_credentials(create_engine("postgresql+psycopg://db.internal/orders"), provider)
```

## 5. Query

Use the engine as usual, directly or through an ORM session. Every new connection signs in with the vault's current
login:

```python
from sqlalchemy import text

with engine.connect() as connection:
    print(connection.execute(text("SELECT current_user, count(*) FROM orders GROUP BY 1")).one())
    # ('orders_app', 2)
```

With asyncio, use `AsyncVaultDatabaseCredentialProvider` and `create_async_engine`:

```python
from sqlalchemy.ext.asyncio import create_async_engine
from masonlab_vault_sqlalchemy import AsyncVaultDatabaseCredentialProvider, use_vault_credentials

provider = AsyncVaultDatabaseCredentialProvider(options)
engine = use_vault_credentials(create_async_engine("postgresql+asyncpg://db.internal/orders"), provider)

async with engine.connect() as connection:
    print((await connection.execute(text("SELECT current_user"))).scalar_one())
```

## 6. Shut down

Dispose of the engine first, then close the provider. Closing revokes the dynamic leases it still holds:

```python
engine.dispose()
provider.close()
# asyncio: await engine.dispose(); await provider.aclose()
```

When the vault rotates a static password, new connections use the new one and pooled connections stay. A dynamic role
gets a new user before the old one expires, and pooled connections of the old user are replaced at their next
checkout. If the database rejects a login anyway, the provider reads the vault again and connects once more. The next
page, [Use Python and SQLAlchemy](../flows/python-sqlalchemy.md), shows each of these steps.

---

<!-- nav -->
- [Documentation home](../README.md#python-reading-order)
- Next: [Use Python and SQLAlchemy](../flows/python-sqlalchemy.md)
