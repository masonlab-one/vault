"""One engine and provider per test, driven the same way for sync and asyncio drivers."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any

from sqlalchemy import Engine, create_engine, text
from sqlalchemy.ext.asyncio import AsyncEngine, create_async_engine

from masonlab_vault_sqlalchemy import (
    AsyncVaultDatabaseCredentialProvider,
    DatabaseCredentials,
    TokenAuth,
    VaultAuth,
    VaultDatabaseCredentialProvider,
    VaultDatabaseOptions,
    VaultRoleKind,
    use_vault_credentials,
)
from tests.integration.containers import ROOT_TOKEN, Database, Vault


@dataclass(frozen=True)
class Driver:
    name: str
    kind: str  # "pg" or "my"
    scheme: str
    is_async: bool

    def url(self, database: Database) -> str:
        name = "postgres" if self.kind == "pg" else "test"
        return f"{self.scheme}://127.0.0.1:{database.port}/{name}"


DRIVERS = [
    Driver("psycopg", "pg", "postgresql+psycopg", is_async=False),
    Driver("asyncpg", "pg", "postgresql+asyncpg", is_async=True),
    Driver("pymysql", "my", "mysql+pymysql", is_async=False),
    Driver("aiomysql", "my", "mysql+aiomysql", is_async=True),
]


class Harness:
    def __init__(self, driver: Driver, vault: Vault, database: Database) -> None:
        self.driver = driver
        self.vault = vault
        self.database = database
        self.sync_provider: VaultDatabaseCredentialProvider | None = None
        self.async_provider: AsyncVaultDatabaseCredentialProvider | None = None
        self.sync_engine: Engine | None = None
        self.async_engine: AsyncEngine | None = None

    def options(self, role: str, kind: VaultRoleKind, auth: VaultAuth | None = None, **kw: Any) -> VaultDatabaseOptions:
        return VaultDatabaseOptions(
            address=self.vault.address, role=role, role_kind=kind, auth=auth or TokenAuth(token=ROOT_TOKEN), **kw
        )

    def dynamic_role(self, name: str = "dynamic") -> str:
        return f"{self.driver.kind}-{name}"

    async def open(self, options: VaultDatabaseOptions) -> None:
        url = self.driver.url(self.database)
        if self.driver.is_async:
            self.async_provider = AsyncVaultDatabaseCredentialProvider(options)
            self.async_engine = use_vault_credentials(create_async_engine(url), self.async_provider)
        else:
            self.sync_provider = VaultDatabaseCredentialProvider(options)
            self.sync_engine = use_vault_credentials(create_engine(url), self.sync_provider)

    @property
    def current(self) -> DatabaseCredentials | None:
        provider = self.sync_provider or self.async_provider
        assert provider is not None
        return provider.current

    def invalidate(self, login: DatabaseCredentials) -> bool:
        provider = self.sync_provider or self.async_provider
        assert provider is not None
        return provider.invalidate(login)

    async def get(self) -> DatabaseCredentials:
        if self.async_provider is not None:
            return await self.async_provider.get()
        assert self.sync_provider is not None
        return self.sync_provider.get()

    async def user(self) -> str:
        sql = text(
            "SELECT current_user" if self.driver.kind == "pg" else "SELECT SUBSTRING_INDEX(CURRENT_USER(), '@', 1)"
        )
        if self.async_engine is not None:
            async with self.async_engine.connect() as connection:
                return str((await connection.execute(sql)).scalar_one())
        assert self.sync_engine is not None
        with self.sync_engine.connect() as connection:
            return str(connection.execute(sql).scalar_one())

    async def dispose_pool(self) -> None:
        if self.async_engine is not None:
            await self.async_engine.dispose()
        if self.sync_engine is not None:
            self.sync_engine.dispose()

    async def close(self) -> None:
        await self.dispose_pool()
        if self.async_provider is not None:
            await self.async_provider.aclose()
        if self.sync_provider is not None:
            self.sync_provider.close()
