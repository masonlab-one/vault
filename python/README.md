<p align="center"><img src="https://raw.githubusercontent.com/masonlab-one/vault/main/assets/logo.png" alt="MasonLab" width="96"></p>

# masonlab-vault-sqlalchemy

[![CI](https://github.com/masonlab-one/vault/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/masonlab-one/vault/actions/workflows/ci.yml)
[![PyPI](https://img.shields.io/pypi/v/masonlab-vault-sqlalchemy?label=PyPI)](https://pypi.org/project/masonlab-vault-sqlalchemy/)
[![Python](https://img.shields.io/badge/python-3.11%20%7C%203.12%20%7C%203.13%20%7C%203.14-3776AB)](https://www.python.org/)
[![License: MIT OR Apache-2.0](https://img.shields.io/badge/license-MIT%20OR%20Apache--2.0-blue)](https://github.com/masonlab-one/vault/tree/main/python#licence)
[![Docs](https://img.shields.io/badge/docs-docs.masonlab.one-2563EB)](https://docs.masonlab.one/packages/vault/)

Rotating database credentials for SQLAlchemy 2, synchronous and asyncio, straight from the
[HashiCorp Vault](https://developer.hashicorp.com/vault/docs/secrets/databases) or
[OpenBao](https://openbao.org/docs/secrets/databases/) database secrets engine. The Python sibling of the
[MasonLab.Vault.Database](https://github.com/masonlab-one/vault#readme) .NET packages, with the same behaviour and
option defaults.

Read the password once at start-up and the app breaks at the first rotation; read it on every connection and the vault
takes the load of your pool. This package keeps up for you:

- **Static roles** (`GET {mount}/static-creds/{role}`): the password is cached until a little after the vault's next
  rotation (and at most a minute), and read again in the background. Pooled connections stay open.
- **Dynamic roles** (`GET {mount}/creds/{role}`): the lease is renewed before it ends; when the role's max TTL caps it,
  a new user is issued while the old one still works. New connections sign in as the new user, pooled connections of
  the old user are replaced when next checked out, and the old lease is revoked after a drain time.
- **A rejected login** (PostgreSQL `28P01`, MySQL `1045`, SQL Server `18456`, Oracle `ORA-01017`) makes the provider
  read the login again, and the connect is retried once.
- **Token, AppRole and Kubernetes** auth, with the vault token renewed before it expires.
- Thread-safe sync provider, asyncio provider, and an injectable clock for tests. Logs never hold a password, token or
  secret ID. Depends on SQLAlchemy and httpx only.

## Install

```bash
pip install masonlab-vault-sqlalchemy
pip install "masonlab-vault-sqlalchemy[asyncio]"   # for create_async_engine
```

Python 3.11 or later and SQLAlchemy 2.0 or 2.1, plus your driver (psycopg, asyncpg, PyMySQL, aiomysql, …).

## Use

```python
from sqlalchemy import create_engine, text
from masonlab_vault_sqlalchemy import (
    AppRoleAuth,
    VaultDatabaseCredentialProvider,
    VaultDatabaseOptions,
    VaultRoleKind,
    use_vault_credentials,
)

options = VaultDatabaseOptions(
    address="https://vault.internal:8200",
    role="orders-app",
    role_kind=VaultRoleKind.DYNAMIC,  # or VaultRoleKind.STATIC (the default)
    auth=AppRoleAuth(role_id="…", secret_id_file="/run/secrets/orders-secret-id"),
)
provider = VaultDatabaseCredentialProvider(options)

# No user name or password in the URL: they come from the vault.
engine = use_vault_credentials(create_engine("postgresql+psycopg://db.internal/orders"), provider)

with engine.connect() as connection:
    print(connection.execute(text("select current_user")).scalar_one())

engine.dispose()
provider.close()  # revokes the dynamic leases still held
```

With asyncio:

```python
from sqlalchemy.ext.asyncio import create_async_engine
from masonlab_vault_sqlalchemy import AsyncVaultDatabaseCredentialProvider, use_vault_credentials

provider = AsyncVaultDatabaseCredentialProvider(options)
engine = use_vault_credentials(create_async_engine("postgresql+asyncpg://db.internal/orders"), provider)
...
await engine.dispose()
await provider.aclose()
```

Other ways to sign in: `TokenAuth(token=…)` or `TokenAuth(token_file=…)` (read again at every sign-in, for a Vault
Agent sink), and `KubernetesAuth(role=…)`. Set `namespace=` for Vault Enterprise or OpenBao namespaces.

## How it works with the pool

`use_vault_credentials` adds two SQLAlchemy events to the engine:

| Event | What it does |
| --- | --- |
| `do_connect` | Reads the current login (waiting only when there is none or it has expired), passes it to the driver, and on a rejected login invalidates it, reads a fresh one and connects once more. The pool entry remembers the login. |
| `checkout` | Starts a background refresh when one is due. For a dynamic role, a pooled connection whose user was replaced or whose lease has ended is closed (`DisconnectionError`) and the pool reconnects with the current user. |

Connections in use are never closed by the package. A replaced dynamic user's lease is revoked after
`retired_pool_drain_time` (30 s by default), so keep that above your longest transaction. Set `keep_login_fresh=True`
to renew leases at their refresh time even when the app opens no connections.

## Options

| Option | Default | Meaning |
| --- | --- | --- |
| `address`, `role`, `auth` | required | The vault, the database role, and how to sign in. |
| `role_kind` | `STATIC` | `STATIC` (fixed user, rotating password) or `DYNAMIC` (a user per lease). |
| `mount` | `"database"` | The database secrets engine mount. |
| `namespace` | `None` | Sent as `X-Vault-Namespace`. |
| `refresh_ratio` | 2/3 | Share of a lease or token TTL after which it is renewed. |
| `static_recheck_interval` | 60 s | The longest a static password is reused without asking the vault. |
| `rotation_grace` | 2 s | How long after a scheduled rotation a static password is read again. |
| `failure_retry_delay` | 15 s | After a failed background refresh, how long until the next try. |
| `invalidation_gap` | 5 s | A login read after a rejection is not thrown away again within this time. |
| `retired_pool_drain_time` | 30 s | Dynamic roles: time before a replaced user's lease is revoked. |
| `revoke_retired_leases` | `True` | Dynamic roles: revoke replaced leases, and the current lease on close. |
| `keep_login_fresh` | `False` | Renew in the background without database traffic. |
| `serve_held_login_while_vault_unavailable` | `False` | Keep using the held login past its end while the vault cannot be reached or is sealed. |
| `request_timeout` | 10 s | Timeout of each vault request. |
| `verify` | `True` | TLS verification: a bool, a CA bundle path or an `ssl.SSLContext`. |

The provider constructors also take `http_client=` (your own `httpx.Client` or `httpx.AsyncClient`), `clock=` and
`logger=`. `use_vault_credentials` takes `authentication_failure=` (your own predicate) and `credential_keys=`.

## Documentation

Full guides, one page per flow with diagrams:
[docs.masonlab.one/packages/vault](https://docs.masonlab.one/packages/vault/); the Python page is
[Use Python and SQLAlchemy](https://github.com/masonlab-one/vault/blob/main/docs/flows/python-sqlalchemy.md).

## Compatibility

| Database | Drivers | Tested against |
| --- | --- | --- |
| PostgreSQL 17 and 19 | psycopg 3, asyncpg | OpenBao 2.7 and HashiCorp Vault 2.2 |
| MySQL 8.4 LTS and 9.7 LTS | PyMySQL, aiomysql | OpenBao 2.7 and HashiCorp Vault 2.2 |

Python 3.11 to 3.14, SQLAlchemy 2.0 and 2.1. Other drivers that take `user` and `password` keyword arguments work
through the same events; recognising their rejected logins may need your own `authentication_failure` predicate.

## Contributing

See [CONTRIBUTING.md](https://github.com/masonlab-one/vault/blob/main/CONTRIBUTING.md#python). Security issues: see
[SECURITY.md](https://github.com/masonlab-one/vault/blob/main/SECURITY.md).

## Licence

Licensed under either of [MIT](https://github.com/masonlab-one/vault/blob/main/LICENSE-MIT) or
[Apache-2.0](https://github.com/masonlab-one/vault/blob/main/LICENSE-APACHE), at your option. Vault is a
trademark of HashiCorp; OpenBao is a Linux Foundation project. This package is not affiliated with either.
