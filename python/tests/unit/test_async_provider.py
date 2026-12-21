import asyncio
import logging

import pytest

from masonlab_vault_sqlalchemy import AsyncVaultDatabaseCredentialProvider, VaultCredentialError, VaultRoleKind
from tests.fakes import FakeClock, FakeVault
from tests.unit.helpers import options

pytestmark = pytest.mark.anyio

DYNAMIC = VaultRoleKind.DYNAMIC


def provider(
    vault: FakeVault, clock: FakeClock, kind: VaultRoleKind = VaultRoleKind.STATIC, **kw: object
) -> AsyncVaultDatabaseCredentialProvider:
    return AsyncVaultDatabaseCredentialProvider(
        options(kind, **kw),  # type: ignore[arg-type]
        http_client=vault.async_client(),
        clock=clock,
    )


async def settle(provider: AsyncVaultDatabaseCredentialProvider) -> None:
    for _ in range(50):
        await asyncio.sleep(0)
        if not provider._tasks:
            return


async def test_reads_and_caches_a_static_login() -> None:
    clock = FakeClock()
    vault = FakeVault(clock)
    async with provider(vault, clock) as p:
        first = await p.get()
        assert (first.username, first.password) == ("orders", "pw-orders-0")
        assert await p.get() is first
    assert vault.count("GET", "database/static-creds/orders") == 1


async def test_concurrent_readers_share_one_vault_call() -> None:
    clock = FakeClock()
    vault = FakeVault(clock)
    async with provider(vault, clock) as p:
        logins = await asyncio.gather(*(p.get() for _ in range(10)))
    assert len({id(login) for login in logins}) == 1
    assert vault.count("GET", "database/static-creds/orders") == 1


async def test_background_refresh_after_the_refresh_time() -> None:
    clock = FakeClock()
    vault = FakeVault(clock)
    async with provider(vault, clock, DYNAMIC) as p:
        first = await p.get()
        clock.advance(401)
        assert await p.get() is first
        await settle(p)
        assert vault.count("PUT", "sys/leases/renew") == 1
        current = p.current
        assert current is not None
        assert current.username == first.username
        assert current is not first


async def test_replaced_login_is_revoked_after_the_drain() -> None:
    clock = FakeClock()
    vault = FakeVault(clock, lease_max_ttl=700)
    p = provider(vault, clock, DYNAMIC, retired_pool_drain_time=30, revoke_retired_leases=True)
    first = await p.get()
    clock.advance(401)
    await p.get()
    await settle(p)
    assert p.current is not None
    assert p.current.username != first.username
    assert p.pending_retirements == 1
    clock.advance(31)
    await settle(p)
    assert vault.revoked() == [first.username]
    await p.aclose()
    assert sorted(vault.revoked()) == ["v-app-1", "v-app-2"]


async def test_invalidate_issues_a_new_login() -> None:
    clock = FakeClock()
    vault = FakeVault(clock)
    async with provider(vault, clock, DYNAMIC) as p:
        first = await p.get()
        assert p.invalidate(first)
        assert (await p.get()).username != first.username


async def test_peek_starts_a_refresh_without_waiting() -> None:
    clock = FakeClock()
    vault = FakeVault(clock)
    async with provider(vault, clock, DYNAMIC) as p:
        assert p.peek() is None  # no loop bound yet: nothing starts
        first = await p.get()
        p.invalidate(first)
        assert p.peek() is not None
        await settle(p)
        assert p.current is not None
        assert p.current.username != first.username


async def test_failure_keeps_the_login_then_raises(caplog: pytest.LogCaptureFixture) -> None:
    clock = FakeClock()
    vault = FakeVault(clock, static_ttl=100)
    async with provider(vault, clock) as p:
        first = await p.get()
        vault.unreachable = True
        clock.advance(61)
        with caplog.at_level(logging.WARNING, "masonlab_vault_sqlalchemy"):
            assert await p.get() is first
            await settle(p)
        assert "Refreshing the database login orders failed, keeping it" in caplog.text
        clock.advance(50)
        with pytest.raises(VaultCredentialError):
            await p.get()


async def test_keep_login_fresh_renews_without_reads() -> None:
    clock = FakeClock()
    vault = FakeVault(clock)
    p = provider(vault, clock, DYNAMIC, keep_login_fresh=True)
    await p.get()
    clock.advance(401)
    await settle(p)
    assert vault.count("PUT", "sys/leases/renew") == 1
    await p.aclose()
    assert clock.pending == 0


async def test_closed_provider_refuses_reads() -> None:
    clock = FakeClock()
    p = provider(FakeVault(clock), clock)
    await p.aclose()
    with pytest.raises(RuntimeError, match="closed"):
        await p.get()


def test_one_event_loop_only() -> None:
    clock = FakeClock()
    p = provider(FakeVault(clock), clock)
    asyncio.run(p.get())
    with pytest.raises(RuntimeError, match="one event loop only"):
        asyncio.run(p.get())
