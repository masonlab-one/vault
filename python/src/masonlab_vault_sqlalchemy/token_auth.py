"""Token auth."""

import os
from dataclasses import dataclass, field

from .vault_auth import VaultAuth


@dataclass(frozen=True, slots=True, kw_only=True)
class TokenAuth(VaultAuth):
    """Signs in with a vault token, given or read from a file.

    The provider looks the token up (``auth/token/lookup-self``) to learn its TTL and renews it when it is renewable; a
    policy without ``lookup-self`` makes it use the token as it is.
    """

    token: str | None = field(default=None, repr=False)
    """The vault token. Give this or :attr:`token_file`."""

    token_file: str | os.PathLike[str] | None = None
    """A file holding the token, read again at every sign-in, so a token a Vault Agent sink renews is used."""

    def validate(self) -> list[str]:
        """Lists what is missing.

        Returns:
            One line per problem.
        """
        if not (self.token or "").strip() and not self.token_file:
            return ["Token auth needs token or token_file."]
        return []
