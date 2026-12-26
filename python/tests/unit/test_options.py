import pytest

from masonlab_vault_sqlalchemy import (
    AppRoleAuth,
    KubernetesAuth,
    TokenAuth,
    VaultDatabaseCredentialProvider,
    VaultDatabaseOptions,
)


def test_defaults_match_the_dotnet_package() -> None:
    options = VaultDatabaseOptions(address="https://v:8200", role="r", auth=TokenAuth(token="t"))
    assert options.validate() == []
    assert options.mount == "database"
    assert options.refresh_ratio == pytest.approx(2 / 3)
    assert (options.static_recheck_interval, options.rotation_grace, options.failure_retry_delay) == (60, 2, 15)
    assert (options.invalidation_gap, options.retired_pool_drain_time, options.request_timeout) == (5, 30, 10)
    assert options.revoke_retired_leases is True
    assert options.keep_login_fresh is False
    assert options.serve_held_login_while_vault_unavailable is False


def test_every_problem_is_listed() -> None:
    options = VaultDatabaseOptions(
        address="vault:8200",
        role=" ",
        mount="/",
        auth=AppRoleAuth(role_id=""),
        refresh_ratio=0.99,
        request_timeout=0,
        retired_pool_drain_time=-1,
    )
    problems = options.validate()
    assert any("address" in p for p in problems)
    assert any("role must" in p for p in problems)
    assert any("mount" in p for p in problems)
    assert "AppRole auth needs role_id." in problems
    assert "AppRole auth needs secret_id or secret_id_file." in problems
    assert "refresh_ratio must be between 0.1 and 0.95." in problems
    assert "request_timeout must be positive." in problems
    assert "retired_pool_drain_time must not be negative." in problems


def test_nan_refresh_ratio_is_refused() -> None:
    options = VaultDatabaseOptions(address="http://v", role="r", auth=TokenAuth(token="t"), refresh_ratio=float("nan"))
    assert "refresh_ratio must be between 0.1 and 0.95." in options.validate()


@pytest.mark.parametrize(
    ("auth", "problem"),
    [
        (TokenAuth(), "Token auth needs token or token_file."),
        (KubernetesAuth(role=""), "Kubernetes auth needs role."),
        (AppRoleAuth(role_id="r", secret_id="s", mount=""), "AppRole auth needs a mount."),
    ],
)
def test_auth_problems(auth: TokenAuth | KubernetesAuth | AppRoleAuth, problem: str) -> None:
    assert problem in VaultDatabaseOptions(address="http://v", role="r", auth=auth).validate()


def test_provider_refuses_unusable_options() -> None:
    with pytest.raises(ValueError, match="Token auth needs token or token_file"):
        VaultDatabaseCredentialProvider(VaultDatabaseOptions(address="http://v", role="r", auth=TokenAuth()))


def test_repr_hides_secrets() -> None:
    text = repr(TokenAuth(token="s3cret")) + repr(AppRoleAuth(role_id="rid", secret_id="s3cret"))
    assert "s3cret" not in text
    assert "rid" in text
