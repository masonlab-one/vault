"""A database login read from the vault."""

from dataclasses import dataclass, field

from .vault_role_kind import VaultRoleKind


@dataclass(frozen=True, slots=True, kw_only=True)
class DatabaseCredentials:
    """A database login read from the vault, with the times the package refreshes and stops using it.

    Times are values of the provider's clock (by default :func:`time.monotonic`), in seconds. ``repr`` never shows the
    password.
    """

    kind: VaultRoleKind
    """The kind of role the login came from."""

    username: str
    """The database user name."""

    password: str = field(repr=False)
    """The database password."""

    lease_id: str | None
    """The vault lease of a dynamic login; None for a static role."""

    renewable: bool
    """True when the vault lets the lease be renewed."""

    lease_duration: float
    """Dynamic role: the lease duration when issued or last renewed. Static role: the time left to the next rotation."""

    issued_at: float
    """When the package read (or last renewed) the login."""

    refresh_at: float
    """From then on, a read refreshes the login in the background and keeps serving this one."""

    expires_at: float
    """From then on, the login is not served; a read waits for a fresh one."""
