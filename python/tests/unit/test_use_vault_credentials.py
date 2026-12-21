"""The engine events, over SQLite's pysqlite dialect with a DBAPI module that checks a user name and password."""

from __future__ import annotations

import sqlite3
import types
from collections.abc import Iterator
from pathlib import Path
from typing import Any

import pytest
from sqlalchemy import create_engine, text
from sqlalchemy.engine import Engine
from sqlalchemy.pool import QueuePool

from masonlab_vault_sqlalchemy import (
    AsyncVaultDatabaseCredentialProvider,
    VaultDatabaseCredentialProvider,
    VaultRoleKind,
    use_vault_credentials,
)
from tests.fakes import FakeClock, FakeVault
from tests.unit.helpers import options, sync_provider


class RejectedLogin(sqlite3.OperationalError):
    sqlstate = "28P01"


class FakeDatabase:
    """Accepts a set of logins and records each connect's user name."""

    def __init__(self, path: Path) -> None:
        self.path = path
        self.accepted: dict[str, str] = {}
        self.connects: list[tuple[str | None, str | None]] = []
        self.module = types.ModuleType("fake_sqlite")
        self.module.__dict__.update({k: v for k, v in vars(sqlite3).items() if not k.startswith("__")})
        self.module.connect = self.connect  # type: ignore[attr-defined]

    def connect(self, *args: Any, **kwargs: Any) -> sqlite3.Connection:
        user = kwargs.pop("user", None)
        password = kwargs.pop("password", None) or kwargs.pop("pw", None)
        self.connects.append((user, password))
        if self.accepted.get(user or "") != password:
            raise RejectedLogin(f'password authentication failed for user "{user}"')
        kwargs["check_same_thread"] = False
        connection: sqlite3.Connection = sqlite3.connect(str(self.path), **kwargs)
        return connection


@pytest.fixture
def clock() -> FakeClock:
    return FakeClock()


@pytest.fixture
def vault(clock: FakeClock) -> FakeVault:
    return FakeVault(clock)


@pytest.fixture
def database(tmp_path: Path) -> FakeDatabase:
    return FakeDatabase(tmp_path / "db.sqlite")


_engines: list[Engine] = []


@pytest.fixture(autouse=True)
def _dispose_engines() -> Iterator[None]:
    yield
    while _engines:
        _engines.pop().dispose()


def engine_for(database: FakeDatabase, provider: VaultDatabaseCredentialProvider, **kw: Any) -> Engine:
    engine = create_engine(f"sqlite:///{database.path}", module=database.module, poolclass=QueuePool)
    _engines.append(engine)
    return use_vault_credentials(engine, provider, **kw)


def user_of(engine: Engine) -> str | None:
    with engine.connect() as connection:
        connection.execute(text("select 1"))
        record = connection.connection._connection_record
        assert record is not None
        login = record.info["masonlab_vault_sqlalchemy.login"]
        name: str = login.username
        return name


def test_new_connections_sign_in_with_the_vault_login(
    vault: FakeVault, clock: FakeClock, database: FakeDatabase
) -> None:
    database.accepted["orders"] = "pw-orders-0"
    engine = engine_for(database, sync_provider(vault, clock))
    assert user_of(engine) == "orders"
    assert database.connects == [("orders", "pw-orders-0")]


def test_a_rejected_static_password_is_read_again_and_retried_once(
    vault: FakeVault, clock: FakeClock, database: FakeDatabase
) -> None:
    provider = sync_provider(vault, clock)
    provider.get()  # caches pw-orders-0
    database.accepted["orders"] = vault.rotate("orders")  # rotated by hand, cache not yet expired
    engine = engine_for(database, provider)
    assert user_of(engine) == "orders"
    assert [c[1] for c in database.connects] == ["pw-orders-0", database.accepted["orders"]]


def test_a_second_rejection_reaches_the_caller(vault: FakeVault, clock: FakeClock, database: FakeDatabase) -> None:
    engine = engine_for(database, sync_provider(vault, clock))
    with pytest.raises(Exception, match="password authentication failed") as raised:
        engine.connect()
    assert len(database.connects) == 2
    assert raised.type.__name__ == "OperationalError"


def test_other_failures_are_not_retried(vault: FakeVault, clock: FakeClock, database: FakeDatabase) -> None:
    engine = engine_for(database, sync_provider(vault, clock), authentication_failure=lambda error: False)
    with pytest.raises(Exception, match="password authentication failed"):
        engine.connect()
    assert len(database.connects) == 1


def test_credential_keys(vault: FakeVault, clock: FakeClock, database: FakeDatabase) -> None:
    database.accepted["orders"] = "pw-orders-0"
    engine = engine_for(database, sync_provider(vault, clock), credential_keys=("user", "pw"))
    assert user_of(engine) == "orders"
    with pytest.raises(TypeError):
        use_vault_credentials(engine, sync_provider(vault, clock), credential_keys=("user",))


class _AcceptAll(dict[str, str]):
    def get(self, key: str, default: Any = None) -> Any:
        return f"pw-dyn-{key.rsplit('-', 1)[1]}"


def test_dynamic_user_switch_recycles_pooled_connections_and_revokes_the_old_lease(
    vault: FakeVault, clock: FakeClock, database: FakeDatabase
) -> None:
    database.accepted = _AcceptAll()
    provider = sync_provider(vault, clock, VaultRoleKind.DYNAMIC, retired_pool_drain_time=30)
    engine = engine_for(database, provider)
    assert user_of(engine) == "v-app-1"
    assert user_of(engine) == "v-app-1"  # pooled
    assert len(database.connects) == 1

    held = engine.connect()  # in use while the user changes
    provider.invalidate(provider.get())  # as after a rejection
    assert user_of(engine) == "v-app-2"
    held.execute(text("select 1"))  # a connection in use keeps working
    held.close()
    assert user_of(engine) == "v-app-2"  # the returned v-app-1 connection is replaced at checkout
    assert [c[0] for c in database.connects].count("v-app-1") == 1

    clock.advance(31)
    assert vault.revoked() == ["v-app-1"]


def test_a_static_rotation_keeps_pooled_connections(vault: FakeVault, clock: FakeClock, database: FakeDatabase) -> None:
    database.accepted["orders"] = "pw-orders-0"
    provider = sync_provider(vault, clock)
    engine = engine_for(database, provider)
    user_of(engine)
    database.accepted["orders"] = vault.rotate("orders")
    provider.invalidate(provider.get())
    provider.get()
    assert user_of(engine) == "orders"
    assert len(database.connects) == 1  # the pooled connection was kept


def test_an_expired_dynamic_lease_recycles_its_connections(
    vault: FakeVault, clock: FakeClock, database: FakeDatabase
) -> None:
    database.accepted = _AcceptAll()
    vault.unreachable = False
    provider = sync_provider(vault, clock, VaultRoleKind.DYNAMIC)
    engine = engine_for(database, provider)
    assert user_of(engine) == "v-app-1"
    clock.advance(601)  # the lease ended without a renewal
    assert user_of(engine) == "v-app-2"


def test_sync_engine_needs_the_sync_provider(vault: FakeVault, clock: FakeClock, database: FakeDatabase) -> None:
    engine = create_engine(f"sqlite:///{database.path}", module=database.module)
    _engines.append(engine)
    provider = AsyncVaultDatabaseCredentialProvider(options(), http_client=vault.async_client(), clock=clock)
    with pytest.raises(TypeError, match="needs a VaultDatabaseCredentialProvider"):
        use_vault_credentials(engine, provider)  # type: ignore[call-overload]
