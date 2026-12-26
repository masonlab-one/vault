# Changelog

All notable changes to `masonlab-vault-sqlalchemy` are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html). The Python package has its own version and release tags
(`py-v*`), separate from the .NET packages.

## [Unreleased]

## [0.2.0] - 2026-12-26

### Added

- `serve_held_login_while_vault_unavailable` (default `False`): while the vault cannot be reached (a failed connection,
  a timeout, or a 5xx answer such as 503 when sealed), the held login keeps being used past its planned end, a dynamic
  lease's expiry or a static role's rotation, instead of failing every connect. Reads do not wait for the vault; it is
  tried again every `failure_retry_delay`, and the first login it serves replaces the held one. A login the database
  rejects is still dropped, and a vault refusal (4xx, such as 403) still fails.
- `vault_unavailable_since` on both providers: when serving the held login through an outage began, for a health
  check.

### Changed

- Tested with PostgreSQL 17 and 19 and MySQL 8.4 and 9.7.

## [0.1.0] - 2026-12-21

The first release.

### Added

- `VaultDatabaseCredentialProvider` (thread-safe) and `AsyncVaultDatabaseCredentialProvider` (asyncio): database logins
  from the HashiCorp Vault or OpenBao database secrets engine, static (`{mount}/static-creds/{role}`) and dynamic
  (`{mount}/creds/{role}`) roles, with the .NET packages' behaviour and defaults: one shared vault call for concurrent
  readers, background refresh at 2/3 of a lease or token TTL, a held login kept while a refresh fails, lease renewal
  and a new user when the role's max TTL caps it, and the replaced lease revoked after `retired_pool_drain_time`.
- `use_vault_credentials(engine, provider)` for `create_engine` and `create_async_engine`: the login is passed to the
  driver at every new connection (`do_connect`), a rejected login is read again and the connect retried once, and a
  pooled connection of a replaced dynamic user is recycled at checkout.
- `is_authentication_failure`: PostgreSQL `28P01`/`28000` (asyncpg, psycopg, psycopg2, pg8000), MySQL `1045`
  (PyMySQL, mysqlclient, aiomysql, asyncmy), SQL Server `18456`, Oracle `ORA-01017`.
- `TokenAuth` (token or token file, renewed when renewable), `AppRoleAuth` and `KubernetesAuth`; vault namespaces.
- `keep_login_fresh`: renew leases at their refresh time without database traffic.
- `Clock` and `SystemClock`, for tests that control time.

[Unreleased]: https://github.com/masonlab-one/vault/compare/py-v0.2.0...HEAD
[0.2.0]: https://github.com/masonlab-one/vault/compare/py-v0.1.0...py-v0.2.0
[0.1.0]: https://github.com/masonlab-one/vault/releases/tag/py-v0.1.0
