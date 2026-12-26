"""Where the database login comes from and how it is kept fresh."""

import math
import ssl
from dataclasses import dataclass
from urllib.parse import urlsplit

from .vault_auth import VaultAuth
from .vault_role_kind import VaultRoleKind


@dataclass(frozen=True, slots=True, kw_only=True)
class VaultDatabaseOptions:
    """Where the database login comes from and how the vault is signed in to. Works with Vault and OpenBao alike.

    Durations are in seconds.
    """

    address: str
    """The vault's address, for example ``https://vault.example.com:8200``."""

    role: str
    """The database secrets engine role to read."""

    auth: VaultAuth
    """How to sign in: :class:`TokenAuth`, :class:`AppRoleAuth` or :class:`KubernetesAuth`."""

    role_kind: VaultRoleKind = VaultRoleKind.STATIC
    """Static role (fixed user, rotating password) or dynamic role (a new user per lease)."""

    mount: str = "database"
    """The mount path of the database secrets engine."""

    namespace: str | None = None
    """The vault namespace (Vault Enterprise, OpenBao namespaces), sent as ``X-Vault-Namespace``."""

    refresh_ratio: float = 2.0 / 3.0
    """The share of a lease or token TTL after which it is renewed (or a new one issued), between 0.1 and 0.95."""

    static_recheck_interval: float = 60.0
    """The longest a static role's password is reused without asking the vault, so a manual rotation is seen too."""

    rotation_grace: float = 2.0
    """How long after a static role's scheduled rotation the password is read again."""

    failure_retry_delay: float = 15.0
    """After a failed background refresh, how long the last login is kept before the next try."""

    serve_held_login_while_vault_unavailable: bool = False
    """Keep serving the held login past its planned end (a dynamic lease's expiry, a static role's rotation) while the
    vault cannot be reached: a failed connection, a timeout, or a 5xx answer such as 503 when sealed. The vault is tried
    again every ``failure_retry_delay``, and the first login it serves replaces the held one. A login the database
    rejects is still dropped, and a vault refusal (4xx, such as 403) still fails. Held in memory only."""

    invalidation_gap: float = 5.0
    """A login read because the database rejected the previous one is not thrown away again within this time."""

    retired_pool_drain_time: float = 30.0
    """Dynamic roles: how long connections of a replaced login keep working before its lease is revoked."""

    revoke_retired_leases: bool = True
    """Dynamic roles: revoke a replaced login's lease once its drain time is over."""

    keep_login_fresh: bool = False
    """Renew the lease (or read the next login) at its refresh time in the background, even with no database traffic."""

    request_timeout: float = 10.0
    """The timeout of each vault request."""

    verify: bool | str | ssl.SSLContext = True
    """TLS verification of the vault: True, False, a CA bundle path or an :class:`ssl.SSLContext`."""

    def validate(self) -> list[str]:
        """Lists what is missing or out of range; empty when the options are usable.

        Returns:
            One line per problem.
        """
        problems: list[str] = []
        parts = urlsplit(self.address)
        if parts.scheme not in ("http", "https") or not parts.netloc:
            problems.append("address must be an absolute http or https URL, such as https://vault.example.com:8200.")
        if not self.mount.strip("/ "):
            problems.append("mount must name the database secrets engine mount.")
        if not self.role.strip():
            problems.append("role must name the database role to read.")
        if not isinstance(self.auth, VaultAuth):
            problems.append("auth must be TokenAuth, AppRoleAuth or KubernetesAuth.")
        else:
            problems.extend(self.auth.validate())
        if not isinstance(self.role_kind, VaultRoleKind):
            problems.append("role_kind must be a VaultRoleKind.")
        if math.isnan(self.refresh_ratio) or not 0.1 <= self.refresh_ratio <= 0.95:
            problems.append("refresh_ratio must be between 0.1 and 0.95.")
        for name in ("static_recheck_interval", "request_timeout"):
            if not getattr(self, name) > 0:
                problems.append(f"{name} must be positive.")
        for name in ("rotation_grace", "failure_retry_delay", "invalidation_gap", "retired_pool_drain_time"):
            if not getattr(self, name) >= 0:
                problems.append(f"{name} must not be negative.")
        return problems
