import logging
import threading
import time

import httpx
import pytest

from masonlab_vault_sqlalchemy import (
    AppRoleAuth,
    KubernetesAuth,
    TokenAuth,
    VaultCredentialError,
    VaultDatabaseCredentialProvider,
    VaultRoleKind,
)
from tests.fakes import FakeClock, FakeVault
from tests.unit.helpers import options, sync_provider

STATIC = VaultRoleKind.STATIC
DYNAMIC = VaultRoleKind.DYNAMIC


@pytest.fixture
def clock() -> FakeClock:
    return FakeClock()


@pytest.fixture
def vault(clock: FakeClock) -> FakeVault:
    return FakeVault(clock)


def wait_for(condition: object, timeout: float = 5.0) -> None:
    deadline = time.monotonic() + timeout
    while not condition():  # type: ignore[operator]
        assert time.monotonic() < deadline, "condition not met in time"
        time.sleep(0.005)


class TestStaticRole:
    def test_reads_the_static_login_and_times_it(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock)
        login = provider.get()
        assert (login.username, login.password, login.kind) == ("orders", "pw-orders-0", STATIC)
        assert login.lease_id is None
        assert login.refresh_at == clock.now() + 60  # recheck interval comes before the rotation
        assert login.expires_at == clock.now() + 3600 + 2
        assert vault.count("GET", "database/static-creds/orders") == 1
        assert "pw-orders-0" not in repr(login)

    def test_a_held_login_is_served_without_a_vault_call(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock)
        provider.get()
        clock.advance(59)
        provider.get()
        assert vault.count("GET", "database/static-creds/orders") == 1

    def test_rotation_soon_refreshes_after_the_grace(self, vault: FakeVault, clock: FakeClock) -> None:
        vault.static_ttl = 10
        login = sync_provider(vault, clock).get()
        assert login.refresh_at == login.expires_at == clock.now() + 12

    def test_past_refresh_time_serves_the_held_login_and_refreshes_in_the_background(
        self, vault: FakeVault, clock: FakeClock, caplog: pytest.LogCaptureFixture
    ) -> None:
        provider = sync_provider(vault, clock)
        first = provider.get()
        vault.rotate("orders")
        clock.advance(61)
        with caplog.at_level(logging.INFO, "masonlab_vault_sqlalchemy"):
            assert provider.get() is first
            wait_for(lambda: provider.current is not first)
        current = provider.current
        assert current is not None
        assert current.password != first.password
        assert "The vault rotated the password of the database login orders" in caplog.text
        assert current.password not in caplog.text

    def test_concurrent_readers_share_one_vault_call(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock)
        vault.gate = threading.Event()
        results = []
        threads = [threading.Thread(target=lambda: results.append(provider.get())) for _ in range(8)]
        for thread in threads:
            thread.start()
        time.sleep(0.05)
        vault.gate.set()
        for thread in threads:
            thread.join()
        assert len(results) == 8
        assert len({id(r) for r in results}) == 1
        assert vault.count("GET", "database/static-creds/orders") == 1

    def test_failed_background_refresh_keeps_the_login_until_it_expires(
        self, vault: FakeVault, clock: FakeClock
    ) -> None:
        vault.static_ttl = 100
        provider = sync_provider(vault, clock)
        first = provider.get()
        vault.unreachable = True
        clock.advance(61)
        assert provider.get() is first
        wait_for(lambda: vault.count("GET", "database/static-creds/orders") == 2)
        wait_for(lambda: provider._refreshing is None)
        clock.advance(5)  # inside the failure retry delay: no new try
        assert provider.get() is first
        assert vault.count("GET", "database/static-creds/orders") == 2
        clock.advance(40)  # past the expiry
        with pytest.raises(VaultCredentialError, match=r"could not reach the vault at https://vault\.test:8200"):
            provider.get()

    def test_first_read_failure_raises(self, vault: FakeVault, clock: FakeClock) -> None:
        vault.fail("database/static-creds/orders", 503)
        with pytest.raises(VaultCredentialError) as raised:
            sync_provider(vault, clock).get()
        assert raised.value.status_code == 503
        assert "(sealed or in standby): injected failure" in str(raised.value)

    def test_namespace_header(self, vault: FakeVault, clock: FakeClock) -> None:
        sync_provider(vault, clock, namespace="team-a").get()
        assert set(vault.namespaces) == {"team-a"}

    def test_a_login_without_a_password_is_an_error(self, clock: FakeClock) -> None:
        def handler(request: httpx.Request) -> httpx.Response:
            if request.url.path.endswith("lookup-self"):
                return httpx.Response(200, json={"data": {}})
            return httpx.Response(200, json={"data": {"username": "x"}})

        provider = VaultDatabaseCredentialProvider(
            options(), http_client=httpx.Client(transport=httpx.MockTransport(handler)), clock=clock
        )
        with pytest.raises(VaultCredentialError, match="holds no database login at database/static-creds/orders"):
            provider.get()

    def test_a_body_that_is_not_json_is_never_echoed(self, clock: FakeClock) -> None:
        def handler(request: httpx.Request) -> httpx.Response:
            return httpx.Response(200, content=b"password=hunter2")

        provider = VaultDatabaseCredentialProvider(
            options(), http_client=httpx.Client(transport=httpx.MockTransport(handler)), clock=clock
        )
        with pytest.raises(VaultCredentialError) as raised:
            provider.get()
        assert "not the expected JSON" in str(raised.value)
        assert "hunter2" not in str(raised.value)

    def test_timeout_is_named(self, clock: FakeClock) -> None:
        def handler(request: httpx.Request) -> httpx.Response:
            raise httpx.ReadTimeout("slow", request=request)

        provider = VaultDatabaseCredentialProvider(
            options(), http_client=httpx.Client(transport=httpx.MockTransport(handler)), clock=clock
        )
        with pytest.raises(VaultCredentialError, match=r"token lookup at https://vault\.test:8200 timed out"):
            provider.get()


class TestDynamicRole:
    def test_issues_a_login_with_a_lease(self, vault: FakeVault, clock: FakeClock) -> None:
        login = sync_provider(vault, clock, DYNAMIC).get()
        assert login.kind is DYNAMIC
        assert login.username == "v-app-1"
        assert login.lease_id == "database/creds/app/lease-1"
        assert login.expires_at == clock.now() + 600
        assert login.refresh_at == pytest.approx(clock.now() + 400)

    def test_renews_the_lease_at_the_refresh_time(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock, DYNAMIC)
        first = provider.get()
        clock.advance(401)
        provider.get()
        wait_for(lambda: vault.count("PUT", "sys/leases/renew") == 1 and provider._refreshing is None)
        current = provider.current
        assert current is not None
        assert current.username == first.username
        assert current.expires_at == clock.now() + 600
        assert vault.count("GET", "database/creds/app") == 1

    def test_a_capped_lease_issues_the_next_login_and_revokes_the_old_one_after_the_drain(
        self, vault: FakeVault, clock: FakeClock
    ) -> None:
        vault.lease_max_ttl = 700
        provider = sync_provider(vault, clock, DYNAMIC, retired_pool_drain_time=30)
        first = provider.get()
        clock.advance(401)
        provider.get()
        wait_for(lambda: provider.current is not None and provider.current.username != first.username)
        assert provider.pending_retirements == 1
        assert vault.revoked() == []
        clock.advance(29)
        assert vault.revoked() == []
        clock.advance(2)
        assert vault.revoked() == [first.username]
        assert provider.pending_retirements == 0

    def test_retired_leases_stay_when_revocation_is_off(self, vault: FakeVault, clock: FakeClock) -> None:
        vault.lease_max_ttl = 700
        provider = sync_provider(vault, clock, DYNAMIC, revoke_retired_leases=False)
        first = provider.get()
        clock.advance(401)
        provider.get()
        wait_for(lambda: provider.current is not None and provider.current.username != first.username)
        clock.advance(60)
        assert provider.pending_retirements == 0
        assert vault.revoked() == []

    def test_lease_bounded_by_the_token(self, vault: FakeVault, clock: FakeClock) -> None:
        vault.token_ttl = 300
        provider = sync_provider(vault, clock, DYNAMIC, auth=AppRoleAuth(role_id="role-id-1", secret_id="secret-id-1"))
        login = provider.get()
        assert login.expires_at == clock.now() + 300

    def test_a_failed_renewal_issues_a_new_login(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock, DYNAMIC)
        first = provider.get()
        vault.fail("sys/leases/renew", 400)
        clock.advance(401)
        provider.get()
        wait_for(lambda: provider.current is not None and provider.current.username != first.username)

    def test_close_revokes_pending_and_current_leases(self, vault: FakeVault, clock: FakeClock) -> None:
        vault.lease_max_ttl = 700
        provider = sync_provider(vault, clock, DYNAMIC)
        first = provider.get()
        clock.advance(401)
        provider.get()
        wait_for(lambda: provider.current is not None and provider.current.username != first.username)
        provider.close()
        assert sorted(vault.revoked()) == ["v-app-1", "v-app-2"]
        assert clock.pending == 0
        with pytest.raises(RuntimeError, match="closed"):
            provider.get()

    def test_revocation_failure_is_logged_not_raised(
        self, vault: FakeVault, clock: FakeClock, caplog: pytest.LogCaptureFixture
    ) -> None:
        provider = sync_provider(vault, clock, DYNAMIC)
        provider.get()
        vault.fail("sys/leases/revoke", 403)
        with caplog.at_level(logging.WARNING, "masonlab_vault_sqlalchemy"):
            provider.close()
        assert "Revoking the lease of the retired database login v-app-1 failed" in caplog.text


class TestRejectedLogin:
    def test_invalidate_forces_a_new_login(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock, DYNAMIC)
        first = provider.get()
        assert provider.invalidate(first) is True
        second = provider.get()
        assert second.username != first.username
        assert vault.count("PUT", "sys/leases/renew") == 0

    def test_a_login_read_after_a_rejection_is_kept_for_the_gap(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock)
        first = provider.get()
        assert provider.invalidate(first)
        second = provider.get()
        assert provider.invalidate(second) is False
        assert provider.get() is second
        clock.advance(6)
        assert provider.invalidate(second) is True

    def test_invalidating_an_older_login_keeps_the_newer_one(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock, DYNAMIC)
        first = provider.get()
        provider.invalidate(first)
        second = provider.get()
        assert provider.invalidate(first) is True
        assert provider.get() is second

    def test_invalidate_before_any_read(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock)
        login = provider.get()
        fresh = sync_provider(vault, clock)
        assert fresh.invalidate(login) is False


class TestSignIn:
    def test_token_lookup_learns_the_ttl_and_renews_the_token(self, clock: FakeClock) -> None:
        vault = FakeVault(clock, token_ttl=600, token_renewable=True)
        provider = sync_provider(vault, clock, DYNAMIC)
        provider.get()
        assert vault.count("GET", "auth/token/lookup-self") == 1
        clock.advance(401)  # past the token's and the lease's refresh time
        provider.get()
        wait_for(lambda: vault.count("PUT", "sys/leases/renew") == 1)
        assert vault.count("POST", "auth/token/renew-self") == 1

    def test_a_token_without_lookup_rights_is_used_as_it_is(self, clock: FakeClock) -> None:
        vault = FakeVault(clock, lookup_allowed=False)
        assert sync_provider(vault, clock).get().username == "orders"

    def test_token_file_is_read_at_every_sign_in(self, vault: FakeVault, clock: FakeClock, tmp_path: object) -> None:
        import pathlib

        file = pathlib.Path(str(tmp_path)) / "token"
        file.write_text("root-token\n")
        provider = sync_provider(vault, clock, auth=TokenAuth(token_file=file))
        assert provider.get().username == "orders"

    def test_missing_token_file_names_the_file_not_the_content(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock, auth=TokenAuth(token_file="/nonexistent/token"))
        with pytest.raises(VaultCredentialError, match=r"The token file /nonexistent/token cannot be read \("):
            provider.get()

    def test_app_role_login(self, vault: FakeVault, clock: FakeClock) -> None:
        auth = AppRoleAuth(role_id="role-id-1", secret_id="secret-id-1")
        assert sync_provider(vault, clock, auth=auth).get().username == "orders"
        assert vault.count("POST", "auth/approle/login") == 1

    def test_app_role_refusal_never_shows_the_secret(self, vault: FakeVault, clock: FakeClock) -> None:
        auth = AppRoleAuth(role_id="role-id-1", secret_id="wrong-secret")
        with pytest.raises(VaultCredentialError) as raised:
            sync_provider(vault, clock, auth=auth).get()
        message = str(raised.value)
        assert message == (
            "The vault refused the AppRole login at auth/approle/login: HTTP 400: invalid role or secret ID."
        )
        assert "wrong-secret" not in message

    def test_kubernetes_login(self, vault: FakeVault, clock: FakeClock, tmp_path: object) -> None:
        import pathlib

        jwt = pathlib.Path(str(tmp_path)) / "sa-token"
        jwt.write_text("eyJ.jwt")
        assert sync_provider(vault, clock, auth=KubernetesAuth(role="app", token_file=jwt)).get()
        assert vault.count("POST", "auth/kubernetes/login") == 1

    def test_a_refused_token_signs_in_again_once(self, vault: FakeVault, clock: FakeClock) -> None:
        auth = AppRoleAuth(role_id="role-id-1", secret_id="secret-id-1")
        provider = sync_provider(vault, clock, auth=auth)
        provider.get()
        vault.tokens = {k: v for k, v in vault.tokens.items() if not k.startswith("token-")}  # revoke app tokens
        clock.advance(61)
        provider.invalidate(provider.get())
        assert provider.get().username == "orders"
        assert vault.count("POST", "auth/approle/login") == 2

    def test_token_at_max_ttl_signs_in_again(self, clock: FakeClock) -> None:
        vault = FakeVault(clock, token_ttl=90, token_renewable=True, token_max_ttl=90)
        auth = AppRoleAuth(role_id="role-id-1", secret_id="secret-id-1")
        provider = sync_provider(vault, clock, auth=auth)
        provider.get()
        clock.advance(61)
        provider.get()
        wait_for(lambda: vault.count("GET", "database/static-creds/orders") == 2)
        assert vault.count("POST", "auth/token/renew-self") == 1
        assert vault.count("POST", "auth/approle/login") == 2


class TestKeepLoginFresh:
    def test_renews_without_reads(self, vault: FakeVault, clock: FakeClock) -> None:
        provider = sync_provider(vault, clock, DYNAMIC, keep_login_fresh=True)
        provider.get()
        assert clock.pending == 1
        clock.advance(401)
        assert vault.count("PUT", "sys/leases/renew") == 1
        clock.advance(401)
        assert vault.count("PUT", "sys/leases/renew") == 2
        provider.close()
        assert clock.pending == 0

    def test_switches_user_near_max_ttl_without_reads(self, vault: FakeVault, clock: FakeClock) -> None:
        vault.lease_max_ttl = 700
        provider = sync_provider(vault, clock, DYNAMIC, keep_login_fresh=True, retired_pool_drain_time=10)
        provider.get()
        clock.advance(401)
        current = provider.current
        assert current is not None
        assert current.username == "v-app-2"
        clock.advance(11)
        assert vault.revoked() == ["v-app-1"]
