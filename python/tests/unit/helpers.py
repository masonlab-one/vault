from __future__ import annotations

from typing import Any

from masonlab_vault_sqlalchemy import (
    TokenAuth,
    VaultAuth,
    VaultDatabaseCredentialProvider,
    VaultDatabaseOptions,
    VaultRoleKind,
)
from tests.fakes import FakeClock, FakeVault

ADDRESS = "https://vault.test:8200"


def options(
    kind: VaultRoleKind = VaultRoleKind.STATIC, auth: VaultAuth | None = None, **kw: Any
) -> VaultDatabaseOptions:
    role = "orders" if kind is VaultRoleKind.STATIC else "app"
    return VaultDatabaseOptions(
        address=ADDRESS, role=role, role_kind=kind, auth=auth or TokenAuth(token="root-token"), **kw
    )


def sync_provider(
    vault: FakeVault, clock: FakeClock, kind: VaultRoleKind = VaultRoleKind.STATIC, **kw: Any
) -> VaultDatabaseCredentialProvider:
    auth = kw.pop("auth", None)
    return VaultDatabaseCredentialProvider(options(kind, auth, **kw), http_client=vault.sync_client(), clock=clock)
