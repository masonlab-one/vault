"""The base of the ways to sign in to the vault."""

from abc import ABC, abstractmethod


class VaultAuth(ABC):
    """How the provider signs in to the vault: :class:`TokenAuth`, :class:`AppRoleAuth` or :class:`KubernetesAuth`."""

    __slots__ = ()

    @abstractmethod
    def validate(self) -> list[str]:
        """Lists what is missing; empty when the settings are usable.

        Returns:
            One line per problem.
        """
