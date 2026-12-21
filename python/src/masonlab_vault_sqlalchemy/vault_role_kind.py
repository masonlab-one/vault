"""The kind of database secrets engine role a login is read from."""

from enum import Enum


class VaultRoleKind(Enum):
    """Static role (fixed user, rotating password) or dynamic role (a new user per lease)."""

    STATIC = "static"
    """One fixed database user whose password the vault rotates; read from ``{mount}/static-creds/{role}``."""

    DYNAMIC = "dynamic"
    """A new database user for every lease, dropped when the lease ends; read from ``{mount}/creds/{role}``."""
