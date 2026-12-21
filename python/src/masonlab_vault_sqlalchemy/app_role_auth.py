"""AppRole auth."""

import os
from dataclasses import dataclass, field

from .vault_auth import VaultAuth


@dataclass(frozen=True, slots=True, kw_only=True)
class AppRoleAuth(VaultAuth):
    """Signs in with an AppRole role ID and secret ID (``POST auth/{mount}/login``)."""

    role_id: str
    """The AppRole role ID."""

    secret_id: str | None = field(default=None, repr=False)
    """The secret ID. Give this or :attr:`secret_id_file`."""

    secret_id_file: str | os.PathLike[str] | None = None
    """A file holding the secret ID, read again at every sign-in."""

    mount: str = "approle"
    """The auth mount path."""

    def validate(self) -> list[str]:
        """Lists what is missing.

        Returns:
            One line per problem.
        """
        problems: list[str] = []
        if not self.role_id.strip():
            problems.append("AppRole auth needs role_id.")
        if not (self.secret_id or "") and not self.secret_id_file:
            problems.append("AppRole auth needs secret_id or secret_id_file.")
        if not self.mount.strip("/ "):
            problems.append("AppRole auth needs a mount.")
        return problems
