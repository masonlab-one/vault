# Troubleshooting and FAQ

_Step 3 of 3 in the [Python reading order](../README.md#python-reading-order)._

Fixes for the errors people hit first with `masonlab-vault-sqlalchemy`, and answers to common questions. The errors come
from the first connection, because the provider signs in to the vault on first use. Errors from the vault are
`VaultCredentialError`.

## Errors

### `ValueError: The vault database options are not usable: …`

Raised by the provider's constructor, listing every option that is wrong at once, such as `address must be an absolute
http or https URL`. Fix each one it names; see [Use Python and SQLAlchemy](../flows/python-sqlalchemy.md) for the
options.

### `The vault refused the database credentials read at database/static-creds/…: HTTP 400: unknown role: …`

The role does not exist on that mount, or `role_kind` names the wrong kind: a static role is read at `static-creds/`,
a dynamic one at `creds/`. Check `mount`, `role` and `role_kind` against `vault list database/static-roles` and
`vault list database/roles`.

### `The vault refused the … HTTP 403 (permission denied or the token is no longer valid): permission denied.`

The token's policy lacks `read` on that path, or the token expired or was revoked. A dynamic role also needs `update`
on `sys/leases/renew` and `sys/leases/revoke`; the policy is in
[Getting started](getting-started.md#1-set-up-the-vault-role).

### `The vault refused the … HTTP 503 (sealed or in standby)`

The vault is sealed, or the node is a standby without request forwarding. A login already held keeps being used until
it expires; the provider retries after `failure_retry_delay` (15 s). To keep it past that, see
[Ride out a vault outage](#ride-out-a-vault-outage).

### Ride out a vault outage

By default a login is not used past its end: a dynamic lease's expiry, or a static role's next rotation. When the vault
is down longer than that, reads fail with `VaultCredentialError`. Set `serve_held_login_while_vault_unavailable` to keep
using the held login instead:

```python
provider = VaultDatabaseCredentialProvider(
    VaultDatabaseOptions(
        # ...
        serve_held_login_while_vault_unavailable=True,
    )
)
```

- It covers a vault that does not answer (a failed connection or a timeout) and a 5xx answer, such as 503 when sealed.
  A refusal (403 for a revoked token or role, any other 4xx) still fails as before.
- A dynamic user outlives its lease only because the vault is not there to drop it; a static role's password is not
  rotated while the vault is down. When the database rejects the held login, it is dropped as usual and the next read
  waits for the vault.
- The vault is tried again every `failure_retry_delay`; reads do not wait for it. The first login it serves replaces
  the held one.
- One warning when the outage starts, debug lines while it lasts, and an info line when the vault answers again.
- The login is kept in memory only: a process that starts during an outage has none to use.
- Static roles: the held password is already used until the next rotation plus `rotation_grace` without the option,
  so the option matters only past a rotation the vault could not make. One window stays open: if the vault goes down
  in the 1 to 2 seconds between a rotation and the app reading the new password, the held password is the old one.
  The database refuses it, the provider stops serving it (with a warning), and new connects fail until the vault is
  back. Open connections keep working.

`provider.vault_unavailable_since` tells when serving the held login began (seconds of the provider's clock), and is
unset while the vault serves logins; a health check can report degraded while it is set.

### `The token lookup could not reach the vault at …: connection failed (ConnectError).`

The vault is not reachable at `address`: wrong host or port, `http` in place of `https`, a firewall, or a TLS error.
For a private CA, see [How do I trust a private CA?](#how-do-i-trust-a-private-ca) below.

### `The token file … cannot be read (FileNotFoundError).` or `… is empty.`

The file in `token_file` or `secret_id_file` is missing, unreadable or empty. With Vault Agent, check the sink path; on
Kubernetes, check the volume mount.

### `TypeError: An asyncio engine needs an AsyncVaultDatabaseCredentialProvider.`

`create_async_engine` needs `AsyncVaultDatabaseCredentialProvider`, and `create_engine` needs
`VaultDatabaseCredentialProvider` (the other `TypeError`). Pick the provider that matches the engine.

### `RuntimeError: An AsyncVaultDatabaseCredentialProvider is used from one event loop only.`

An async provider was used from a second event loop, such as a test framework that starts a loop per test. Create one
provider per loop.

### A rejected login reaches my code

The provider read a fresh login after the first rejection and the database refused that one too. The vault's stored
password no longer matches the database: someone changed it in the database directly. Rotate it through the vault
(`vault write -f database/rotate-role/orders-app`). For a driver whose rejection is not recognised, pass your own
check: `use_vault_credentials(engine, provider, authentication_failure=...)`.

### MySQL: `caching_sha2_password` or `RSA public key is not available`

Users the vault creates on MySQL 8.4 and later sign in with `caching_sha2_password`, which needs TLS or the server's
RSA key. Connect over TLS (for PyMySQL, `connect_args={"ssl": {"ca": "/path/to/ca.pem"}}`), or install
`PyMySQL[rsa]`, which adds the `cryptography` package that the RSA key exchange needs.

### `RuntimeError: The vault database credential provider is closed.`

The engine was used after `provider.close()`. Dispose of the engines first, then close the provider.

## Questions

### Does every connection call the vault?

No. The provider holds the login in memory and only calls the vault when it is due: a static password a little after
its next rotation (at most every `static_recheck_interval`, 60 s), a dynamic lease at two thirds of its TTL. The
refresh runs in the background while the current login keeps being used.

### Which drivers work?

psycopg 3 and asyncpg (PostgreSQL), PyMySQL and aiomysql (MySQL) are tested against real databases with every
release. Other drivers work when their `connect` takes the user name and password as keyword arguments; name them with
`credential_keys=("user", "password")` if the defaults (`passwd` for mysqlclient, `password` otherwise) do not fit.

### How do I trust a private CA?

Pass `verify="/path/to/ca.pem"` (or an `ssl.SSLContext`) in `VaultDatabaseOptions`. For a client certificate or a
proxy, pass your own `httpx.Client` (or `httpx.AsyncClient`) as `http_client=` to the provider.

### Can I use Vault Agent?

Yes. Use `TokenAuth(token_file=...)` with the agent's sink file; it is read again at every sign-in, so the agent can
renew or replace the token.

### How do I see what it does?

The package logs to the `masonlab_vault_sqlalchemy` logger: sign-ins, renewals, rotations and revocations, never a
password, token or secret ID. Turn it on with `logging.getLogger("masonlab_vault_sqlalchemy").setLevel(logging.INFO)`,
or pass your own with `logger=`.

### Does it work with OpenBao and HashiCorp Vault?

Yes, both, through the same HTTP API. Every release is tested against OpenBao 2.7 and HashiCorp Vault 2.2.

---

<!-- nav -->
- Previous: [Use Python and SQLAlchemy](../flows/python-sqlalchemy.md)
- [Documentation home](../README.md#python-reading-order)
