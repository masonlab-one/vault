"""Database logins from HashiCorp Vault or OpenBao for SQLAlchemy engines, sync and asyncio.

Static roles (a fixed user whose password the vault rotates) and dynamic roles (a new user per lease) keep working
when the vault rotates or replaces the login: new connections sign in with the current login, a rejected login is read
again and retried once, and a replaced dynamic user's pooled connections are recycled and its lease revoked.
"""

from importlib.metadata import PackageNotFoundError, version

from .app_role_auth import AppRoleAuth
from .async_vault_database_credential_provider import AsyncVaultDatabaseCredentialProvider
from .authentication_failure import is_authentication_failure
from .clock import Cancellable, Clock
from .database_credentials import DatabaseCredentials
from .kubernetes_auth import KubernetesAuth
from .system_clock import SystemClock
from .token_auth import TokenAuth
from .use_vault_credentials import use_vault_credentials
from .vault_auth import VaultAuth
from .vault_credential_error import VaultCredentialError
from .vault_database_credential_provider import VaultDatabaseCredentialProvider
from .vault_database_options import VaultDatabaseOptions
from .vault_role_kind import VaultRoleKind

try:
    __version__ = version("masonlab-vault-sqlalchemy")
except PackageNotFoundError:  # pragma: no cover - running from a source tree without installing
    __version__ = "0.0.0"

__all__ = [
    "AppRoleAuth",
    "AsyncVaultDatabaseCredentialProvider",
    "Cancellable",
    "Clock",
    "DatabaseCredentials",
    "KubernetesAuth",
    "SystemClock",
    "TokenAuth",
    "VaultAuth",
    "VaultCredentialError",
    "VaultDatabaseCredentialProvider",
    "VaultDatabaseOptions",
    "VaultRoleKind",
    "__version__",
    "is_authentication_failure",
    "use_vault_credentials",
]
