import asyncio
import logging
import time

import pytest

from masonlab_vault_sqlalchemy import (
    AsyncVaultDatabaseCredentialProvider,
    VaultCredentialError,
    VaultDatabaseCredentialProvider,
    VaultRoleKind,
)
from tests.fakes import FakeClock, FakeVault
from tests.unit.helpers import options, sync_provider

DYNAMIC = VaultRoleKind.DYNAMIC
CREDS = "database/creds/app"
LOGGER = "masonlab_vault_sqlalchemy"


@pytest.fixture
def clock() -> FakeClock:
    return FakeClock()


@pytest.fixture
def vault(clock: FakeClock) -> FakeVault:
    return FakeVault(clock)


def serving(vault: FakeVault, clock: FakeClock, **kw: object) -> VaultDatabaseCredentialProvider:
    kw.setdefault("serve_held_login_while_vault_unavailable", True)
    return sync_provider(vault, clock, DYNAMIC, **kw)


def seal(vault: FakeVault) -> None:
    vault.fail(CREDS, *[503] * 50)
    vault.fail("sys/leases/renew", *[503] * 50)


def wait_for(condition: object, timeout: float = 5.0) -> None:
    deadline = time.monotonic() + timeout
    while not condition():  # type: ignore[operator]
        assert time.monotonic() < deadline, "condition not met in time"
        time.sleep(0.005)


def test_serves_the_held_login_past_its_end_while_the_vault_is_sealed(
    vault: FakeVault, clock: FakeClock, caplog: pytest.LogCaptureFixture
) -> None:
    provider = serving(vault, clock)
    first = provider.get()
    seal(vault)
    clock.advance(601)
    with caplog.at_level(logging.DEBUG, LOGGER):
        assert provider.get() is first
    assert provider.vault_unavailable_since == clock.now()
    warnings = [r for r in caplog.records if r.levelno == logging.WARNING and "past its planned end" in r.message]
    assert len(warnings) == 1


def test_serves_the_held_login_when_the_vault_cannot_be_reached(vault: FakeVault, clock: FakeClock) -> None:
    provider = serving(vault, clock)
    first = provider.get()
    vault.unreachable = True
    clock.advance(601)
    assert provider.get() is first
    assert provider.vault_unavailable_since is not None


def test_without_the_option_an_expired_login_is_not_served(vault: FakeVault, clock: FakeClock) -> None:
    provider = serving(vault, clock, serve_held_login_while_vault_unavailable=False)
    provider.get()
    seal(vault)
    clock.advance(601)
    with pytest.raises(VaultCredentialError) as raised:
        provider.get()
    assert raised.value.status_code == 503
    assert provider.vault_unavailable_since is None


def test_a_vault_refusal_still_fails(vault: FakeVault, clock: FakeClock) -> None:
    provider = serving(vault, clock)
    provider.get()
    vault.fail(CREDS, 403, 403)  # the second after signing in again
    clock.advance(601)
    with pytest.raises(VaultCredentialError) as raised:
        provider.get()
    assert raised.value.status_code == 403
    assert provider.vault_unavailable_since is None


def test_reads_do_not_wait_and_the_vault_is_tried_again_after_the_retry_delay(
    vault: FakeVault, clock: FakeClock, caplog: pytest.LogCaptureFixture
) -> None:
    provider = serving(vault, clock)
    first = provider.get()
    seal(vault)
    clock.advance(601)
    with caplog.at_level(logging.DEBUG, LOGGER):
        provider.get()
        tries = vault.count("GET", CREDS)
        for _ in range(5):
            assert provider.get() is first
        assert vault.count("GET", CREDS) == tries
        clock.advance(15)
        assert provider.get() is first
        wait_for(lambda: vault.count("GET", CREDS) == tries + 1)
        wait_for(lambda: provider._refreshing is None)
    assert "still cannot be reached" in caplog.text
    assert sum("past its planned end" in r.message for r in caplog.records) == 1


def test_the_first_login_the_vault_serves_again_replaces_the_held_one(
    vault: FakeVault, clock: FakeClock, caplog: pytest.LogCaptureFixture
) -> None:
    provider = serving(vault, clock)
    first = provider.get()
    vault.unreachable = True
    clock.advance(601)
    provider.get()
    vault.unreachable = False
    clock.advance(15)
    with caplog.at_level(logging.INFO, LOGGER):
        assert provider.get() is first
        wait_for(lambda: provider.current is not first)
    assert provider.get().username != first.username
    assert provider.vault_unavailable_since is None
    assert "The vault answered again" in caplog.text


def test_a_login_the_database_rejects_is_dropped_even_during_an_outage(
    vault: FakeVault, clock: FakeClock, caplog: pytest.LogCaptureFixture
) -> None:
    provider = serving(vault, clock)
    first = provider.get()
    vault.unreachable = True
    clock.advance(601)
    provider.get()
    assert provider.invalidate(first)
    with caplog.at_level(logging.WARNING, LOGGER), pytest.raises(VaultCredentialError):
        provider.get()
    assert provider.vault_unavailable_since is None
    assert "Stopped serving the held database login" in caplog.text


def test_serves_a_static_password_across_its_rotation_time(vault: FakeVault, clock: FakeClock) -> None:
    provider = sync_provider(
        vault, clock, serve_held_login_while_vault_unavailable=True, static_recheck_interval=7200.0
    )
    first = provider.get()
    vault.unreachable = True
    clock.advance(3600 + 2.001)
    assert provider.get().password == first.password
    assert provider.vault_unavailable_since is not None


@pytest.mark.anyio
async def test_the_async_provider_serves_the_held_login_too(clock: FakeClock) -> None:
    vault = FakeVault(clock)
    async with AsyncVaultDatabaseCredentialProvider(
        options(DYNAMIC, serve_held_login_while_vault_unavailable=True),
        http_client=vault.async_client(),
        clock=clock,
    ) as provider:
        first = await provider.get()
        vault.unreachable = True
        clock.advance(601)
        assert await provider.get() is first
        assert provider.vault_unavailable_since == clock.now()
        vault.unreachable = False
        clock.advance(15)
        await provider.get()
        for _ in range(50):
            if provider.current is not first:
                break
            await asyncio.sleep(0)
        assert provider.current is not first
        assert provider.vault_unavailable_since is None
