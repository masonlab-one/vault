"""Static and dynamic roles from a real OpenBao and HashiCorp Vault, on PostgreSQL 17 and MySQL 8.4."""

from __future__ import annotations

import asyncio
import time
import uuid
from collections.abc import AsyncIterator

import pytest

from masonlab_vault_sqlalchemy import AppRoleAuth, VaultRoleKind
from tests.integration.containers import Database, Vault
from tests.integration.harness import DRIVERS, Driver, Harness

pytestmark = pytest.mark.anyio

STATIC = VaultRoleKind.STATIC
DYNAMIC = VaultRoleKind.DYNAMIC


@pytest.fixture(params=DRIVERS, ids=[d.name for d in DRIVERS])
def driver(request: pytest.FixtureRequest) -> Driver:
    driver: Driver = request.param
    return driver


@pytest.fixture
async def harness(driver: Driver, vault: Vault, databases: dict[str, Database]) -> AsyncIterator[Harness]:
    harness = Harness(driver, vault, databases[driver.kind])
    yield harness
    await harness.close()


async def eventually(condition: object, within: float = 20.0) -> None:
    deadline = time.monotonic() + within
    while not condition():  # type: ignore[operator]
        assert time.monotonic() < deadline, "condition not met in time"
        await asyncio.sleep(0.2)


def static_name() -> str:
    return "s" + uuid.uuid4().hex[:10]


async def test_static_role_signs_in(harness: Harness) -> None:
    name = static_name()
    harness.vault.create_static_role(harness.database, name)
    await harness.open(harness.options(name, STATIC))
    assert await harness.user() == name


async def test_static_rotation_is_followed_through_a_rejected_login(harness: Harness) -> None:
    name = static_name()
    harness.vault.create_static_role(harness.database, name)
    await harness.open(harness.options(name, STATIC))
    assert await harness.user() == name
    before = harness.current
    assert before is not None

    harness.vault.rotate(name)  # the cached password is now wrong, and stays cached for the recheck interval
    assert await harness.user() == name  # the pooled connection is kept
    await harness.dispose_pool()
    assert await harness.user() == name  # a new connection is rejected, the login read again, the connect retried
    after = harness.current
    assert after is not None
    assert after.password != before.password


async def test_dynamic_role_issues_a_user_per_lease(harness: Harness) -> None:
    await harness.open(harness.options(harness.dynamic_role(), DYNAMIC))
    user = await harness.user()
    assert user.startswith("v-")
    login = harness.current
    assert login is not None
    assert login.lease_id is not None
    assert login.username == user


async def test_dynamic_switch_recycles_the_pool_and_revokes_the_old_lease(harness: Harness) -> None:
    await harness.open(harness.options(harness.dynamic_role(), DYNAMIC, retired_pool_drain_time=0.5))
    first = await harness.user()
    login = harness.current
    assert login is not None
    assert harness.invalidate(login)
    second = await harness.user()  # the pooled connection of the first user is closed at checkout
    assert second != first
    assert second.startswith("v-")
    await eventually(lambda: not harness.database.login_exists(first))


async def test_a_revoked_lease_is_replaced_on_the_next_connect(harness: Harness) -> None:
    await harness.open(harness.options(harness.dynamic_role(), DYNAMIC))
    first = await harness.user()
    login = harness.current
    assert login is not None
    assert login.lease_id is not None
    harness.vault.revoke(login.lease_id)  # an operator revokes the lease early: the vault drops the user
    await harness.dispose_pool()
    second = await harness.user()  # rejected, invalidated, a new user issued, connect retried
    assert second != first


async def test_app_role_sign_in(harness: Harness) -> None:
    auth = AppRoleAuth(role_id=harness.vault.role_id, secret_id=harness.vault.secret_id)
    await harness.open(harness.options(harness.dynamic_role(), DYNAMIC, auth=auth))
    assert (await harness.user()).startswith("v-")


async def test_lease_is_renewed_then_replaced_at_max_ttl(harness: Harness) -> None:
    # Lease 4 s, max TTL 8 s: renewed at 2/3 of the lease, then a new user before the max TTL ends.
    options = harness.options(harness.dynamic_role("short"), DYNAMIC, keep_login_fresh=True, retired_pool_drain_time=0)
    await harness.open(options)
    first = await harness.user()
    issued = harness.current
    assert issued is not None
    await eventually(lambda: harness.current is not None and harness.current.username != first, within=15)
    second = await harness.user()
    assert second != first
    await eventually(lambda: not harness.database.login_exists(first), within=15)
