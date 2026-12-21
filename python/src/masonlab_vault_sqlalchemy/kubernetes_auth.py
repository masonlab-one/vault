"""Kubernetes auth."""

import os
from dataclasses import dataclass

from .vault_auth import VaultAuth


@dataclass(frozen=True, slots=True, kw_only=True)
class KubernetesAuth(VaultAuth):
    """Signs in with the pod's service account token (``POST auth/{mount}/login``)."""

    role: str
    """The vault role to sign in as."""

    token_file: str | os.PathLike[str] = "/var/run/secrets/kubernetes.io/serviceaccount/token"  # noqa: S105
    """The service account token file, read again at every sign-in."""

    mount: str = "kubernetes"
    """The auth mount path."""

    def validate(self) -> list[str]:
        """Lists what is missing.

        Returns:
            One line per problem.
        """
        problems: list[str] = []
        if not self.role.strip():
            problems.append("Kubernetes auth needs role.")
        if not str(self.token_file).strip():
            problems.append("Kubernetes auth needs token_file.")
        if not self.mount.strip("/ "):
            problems.append("Kubernetes auth needs a mount.")
        return problems
