# Troubleshooting and FAQ

_Step 3 of 3 in the [Node.js reading order](../README.md#nodejs-reading-order)._

Fixes for the errors people hit first with `@masonlab/vault`, and answers to common questions. The errors come from the
first query or checkout, because the provider signs in to the vault on first use.

## Errors

### `The vault database options are not usable: …`

A `TypeError` from the constructor, listing every option that is wrong at once, such as `address must be an absolute
http or https URL` or `AppRole auth needs secretId or secretIdFile.` Fix each one it names; see
[Use Node.js](../flows/node.md#options) for the options.

### `The vault refused the database credentials read at database/static-creds/…: HTTP 400: unknown role: …`

The role does not exist on that mount, or `roleKind` names the wrong kind: a static role is read at `static-creds/`, a
dynamic one at `creds/`. Check `mount`, `role` and `roleKind` against `vault list database/static-roles` and
`vault list database/roles`.

### `The vault refused the … HTTP 403 (permission denied or the token is no longer valid): permission denied.`

The token's policy lacks `read` on that path, or the token expired or was revoked. A dynamic role also needs `update`
on `sys/leases/renew` and `sys/leases/revoke`; the policy is in [Getting started](getting-started.md#1-set-up-the-vault-role).

### `The vault refused the … HTTP 503 (sealed or in standby)`

The vault is sealed, or the node is a standby without request forwarding. A login already held keeps being used until
it expires; the provider retries after `failureRetryDelayMs` (15 s). To keep it past that, see
[Ride out a vault outage](#ride-out-a-vault-outage).

### Ride out a vault outage

By default a login is not used past its end: a dynamic lease's expiry, or a static role's next rotation. When the vault
is down longer than that, reads fail with `VaultCredentialError`. Set `serveHeldLoginWhileVaultUnavailable` to keep
using the held login instead:

```ts
const provider = new VaultDatabaseCredentialProvider({
  // ...
  serveHeldLoginWhileVaultUnavailable: true,
});
```

- It covers a vault that does not answer (a failed connection or a timeout) and a 5xx answer, such as 503 when sealed.
  A refusal (403 for a revoked token or role, any other 4xx) still fails as before.
- A dynamic user outlives its lease only because the vault is not there to drop it; a static role's password is not
  rotated while the vault is down. When the database rejects the held login, it is dropped as usual and the next read
  waits for the vault.
- The vault is tried again every `failureRetryDelayMs`; reads do not wait for it. The first login it serves replaces
  the held one.
- One warning when the outage starts, debug lines while it lasts, and an info line when the vault answers again.
- The login is kept in memory only: a process that starts during an outage has none to use.
- Static roles: the held password is already used until the next rotation plus `rotationGraceMs` without the option,
  so the option matters only past a rotation the vault could not make. One window stays open: if the vault goes down
  in the 1 to 2 seconds between a rotation and the app reading the new password, the held password is the old one.
  The database refuses it, the provider stops serving it (with a warning), and new reads fail until the vault is
  back. Open connections keep working.

`provider.vaultUnavailableSince` tells when serving the held login began (milliseconds of the provider's clock), and is
unset while the vault serves logins; a health check can report degraded while it is set.

### `The token lookup could not reach the vault at …: connection failed (…)`

The vault is not reachable at `address`: wrong host or port, `http` in place of `https`, a firewall, or a TLS error.
For a private CA, see [How do I trust a private CA?](#how-do-i-trust-a-private-ca) below.

### `The token file … cannot be read (ENOENT).` or `The secret ID file … is empty.`

The file in `tokenFile` or `secretIdFile` is missing, unreadable or empty. With Vault Agent, check the sink path; on
Kubernetes, check the volume mount.

### `withVaultCredentials was already applied to this pool.`

Each pool is wrapped once. Wrap it where you create it, and pass the wrapped pool around.

### A rejected login (`28P01`, `1045`) reaches my code

The provider read a fresh login after the first rejection and the database refused that one too. The vault's stored
password no longer matches the database: someone changed it in the database directly. Rotate it through the vault
(`vault write -f database/rotate-role/orders-app`). For a driver error the package does not recognise, pass your own
check: `withVaultCredentials(pool, provider, { isAuthenticationFailure })`.

### `Could not check out a connection that signs in with the current vault login.`

A dynamic role: the pool kept handing out connections of a replaced user, more times than it has connections, so
the hook gave up. Each idle connection of a replaced user is closed at checkout, so this means the login kept changing
while the hook worked, which happens with a very short lease. Give the role a `default_ttl` of minutes or hours, not
seconds.

### MySQL: `caching_sha2_password` or `RSA public key is not available`

Users the vault creates on MySQL 8.4 and later sign in with `caching_sha2_password`, which needs the server's RSA key
on a connection without TLS. Connect over TLS (`ssl: {}`), give the key (`serverPublicKey`), or set
`allowPublicKeyRetrieval: true` on a trusted network.

### `The vault database credential provider is closed.`

The pool was used after `provider.close()`. End the pools first, then close the provider.

## Questions

### Does every query call the vault?

No. The provider holds the login in memory and only calls the vault when it is due: a static password a little after
its next rotation (at most every `staticRecheckIntervalMs`, 60 s), a dynamic lease at two thirds of its TTL. The
refresh runs in the background while the current login keeps being used.

### Does it work with Prisma, Drizzle and Kysely?

Yes, through the pool they run on: Prisma with `@prisma/adapter-pg` (`new PrismaPg(pool)`), Drizzle with
`drizzle({ client: pool })`, and Kysely with its `PostgresDialect` or `MysqlDialect` given the wrapped pool.

### How do I trust a private CA?

Start Node.js with `NODE_EXTRA_CA_CERTS=/path/to/ca.pem`; the built-in `fetch` trusts it. For a client certificate or a
proxy, pass undici's `fetch` with an `Agent` as the provider's second argument:

```ts
import { readFileSync } from 'node:fs';
import { Agent, fetch as undiciFetch } from 'undici';

const agent = new Agent({ connect: { ca: readFileSync('/etc/ssl/vault-ca.pem') } });
const provider = new VaultDatabaseCredentialProvider(options, {
  fetch: (url, init) => undiciFetch(url, { ...init, dispatcher: agent }),
});
```

### Can I use Vault Agent?

Yes. Point `auth: { method: 'token', tokenFile }` at the agent's sink file; it is read again at every sign-in, so the
agent can renew or replace the token.

### How do I see what it does?

Pass a logger as the second argument: `new VaultDatabaseCredentialProvider(options, { logger: console })`, or a pino or
winston logger. It logs sign-ins, renewals, rotations and revocations, never a password, token or secret ID.

### Does it work with OpenBao and HashiCorp Vault?

Yes, both, through the same HTTP API. Every release is tested against OpenBao 2.7 and HashiCorp Vault 2.2.

---

<!-- nav -->
- Previous: [Use Node.js](../flows/node.md)
- [Documentation home](../README.md#nodejs-reading-order)
