# Sign in to the vault

_Step 9 of 15 in the [reading order](../README.md#reading-order)._

How the package gets and keeps a vault token.

## When it runs

At the first read of a login, and again at each refresh when the token is past its own refresh time (by default 2/3 of
its TTL) or the vault refuses it.

## Methods

| `AuthMethod` | Settings | Call |
| --- | --- | --- |
| `Token` (default) | `Token`, or `TokenFile` (read again at every sign-in, for a token a Vault Agent sink keeps fresh) | `GET auth/token/lookup-self` to learn the TTL; a 403 there means the token is used as it is |
| `AppRole` | `RoleId`, and `SecretId` or `SecretIdFile`; `AuthMount` (default `approle`) | `POST auth/{AuthMount}/login` with `role_id` and `secret_id` |
| `Kubernetes` | `KubernetesRole`, `KubernetesTokenFile` (default the pod's service account token); `AuthMount` (default `kubernetes`) | `POST auth/{AuthMount}/login` with `role` and `jwt` |

`Namespace` adds `X-Vault-Namespace` to every call.

## Flow

```mermaid
flowchart TD
    Need["A refresh needs a token"] --> Held{"Token held and before its refresh time?"}
    Held -->|yes| Use["Use it"]
    Held -->|no| Renewable{"Renewable and not expired?"}
    Renewable -->|yes| Renew["POST auth/token/renew-self"]
    Renew --> Extended{"TTL extended?"}
    Extended -->|yes| Use
    Extended -->|"no, max TTL reached"| SignIn["Sign in with the configured method"]
    Renewable -->|no| SignIn
    SignIn --> Use
    Use --> Read["Read the login"]
    Read -->|"403"| Again["Sign in again, read once more"]
```

## Steps

1. A held token before its refresh time is used as it is.
2. Past it, a renewable token is renewed with `renew-self`. If the renewal does not move the expiry (the token's max TTL
   is reached), or fails, the package signs in again.
3. A token without a TTL (a root token, or a token whose lookup is denied) is never renewed.
4. When reading a login answers 403 (a revoked or expired token), the package signs in again and reads once more.

## Why the token matters for dynamic roles

The vault revokes a lease when the token that created it expires. A dynamic login's expiry is therefore the earlier of
its lease end and its token's expiry, and a login is only renewed with the token that created it. After a new sign-in,
the next refresh issues a new login instead. See [Use a dynamic role](dynamic-role.md).

## Failure modes

| Message | Cause |
| --- | --- |
| `The vault refused the AppRole login at auth/approle/login: HTTP 400: invalid role or secret ID` | Wrong role ID or secret ID, or a used-up secret ID. |
| `The token file … cannot be read (FileNotFoundException)` | The file is missing or unreadable. The message names the file, never its content. |
| `… could not reach the vault at https://…: connection failed (NameResolutionError)` | DNS, network or TLS. |

---

<!-- nav -->
- Previous: [Use Python and SQLAlchemy](python-sqlalchemy.md)
- [Documentation home](../README.md)
- Next: [Use a static role](static-role.md)
