"""Connecting a SQLAlchemy engine to a vault login."""

from __future__ import annotations

from collections.abc import Callable, Sequence
from typing import TYPE_CHECKING, Any, TypeVar, overload

import sqlalchemy.util
from sqlalchemy import event, exc
from sqlalchemy.engine import Engine

from .async_vault_database_credential_provider import AsyncVaultDatabaseCredentialProvider
from .authentication_failure import is_authentication_failure
from .database_credentials import DatabaseCredentials
from .vault_database_credential_provider import VaultDatabaseCredentialProvider
from .vault_role_kind import VaultRoleKind

if TYPE_CHECKING:
    from collections.abc import Awaitable

    from sqlalchemy.engine.interfaces import DBAPIConnection, Dialect
    from sqlalchemy.ext.asyncio import AsyncEngine
    from sqlalchemy.pool import ConnectionPoolEntry, PoolProxiedConnection

_LOGIN_KEY = "masonlab_vault_sqlalchemy.login"
_PASSWORD_KEYS = {"mysqldb": "passwd"}

_T = TypeVar("_T")
_AnyEngine = TypeVar("_AnyEngine", "Engine", "AsyncEngine")


def _await(awaitable: Awaitable[_T]) -> _T:
    # SQLAlchemy 2.1 renamed await_only to await_; 2.0 has only the old name.
    wait: Callable[[Awaitable[_T]], _T] = getattr(sqlalchemy.util, "await_", None) or sqlalchemy.util.await_only
    return wait(awaitable)


@overload
def use_vault_credentials(
    engine: Engine,
    provider: VaultDatabaseCredentialProvider,
    *,
    authentication_failure: Callable[[BaseException], bool] = ...,
    credential_keys: Sequence[str] | None = ...,
) -> Engine: ...


@overload
def use_vault_credentials(
    engine: AsyncEngine,
    provider: AsyncVaultDatabaseCredentialProvider,
    *,
    authentication_failure: Callable[[BaseException], bool] = ...,
    credential_keys: Sequence[str] | None = ...,
) -> AsyncEngine: ...


def use_vault_credentials(
    engine: Engine | AsyncEngine,
    provider: VaultDatabaseCredentialProvider | AsyncVaultDatabaseCredentialProvider,
    *,
    authentication_failure: Callable[[BaseException], bool] = is_authentication_failure,
    credential_keys: Sequence[str] | None = None,
) -> Engine | AsyncEngine:
    """Makes every new connection of ``engine`` sign in with the provider's current login.

    * Each new DBAPI connection gets the user name and password at connect time (the ``do_connect`` event), so the
      engine's URL carries neither.
    * When the database rejects the login (``authentication_failure``), the login is invalidated, a fresh one read and
      the connect tried once more.
    * Dynamic roles: once the vault has issued a new user, a pooled connection of the replaced user is closed when it is
      next checked out (``DisconnectionError``), so the pool fills with connections of the new user; connections in use
      keep working, and the replaced lease is revoked after the drain time.
    * Static roles: pooled connections stay; a rotated password applies to new connections only.

    Args:
        engine: An engine from ``create_engine`` with a :class:`VaultDatabaseCredentialProvider`, or from
            ``create_async_engine`` with an :class:`AsyncVaultDatabaseCredentialProvider`.
        provider: Where the login comes from. One provider may serve several engines.
        authentication_failure: Recognises a rejected login; defaults to :func:`is_authentication_failure`.
        credential_keys: The connect arguments for the user name and password, such as ``("user", "password")``;
            None picks them for the dialect (``passwd`` for mysqlclient, ``password`` otherwise).

    Returns:
        ``engine``, for chaining.

    Raises:
        TypeError: The provider does not match the engine (sync with async).
    """
    sync_engine: Engine = engine if isinstance(engine, Engine) else engine.sync_engine
    dialect = sync_engine.dialect
    if dialect.is_async and not isinstance(provider, AsyncVaultDatabaseCredentialProvider):
        raise TypeError("An asyncio engine needs an AsyncVaultDatabaseCredentialProvider.")
    if not dialect.is_async and not isinstance(provider, VaultDatabaseCredentialProvider):
        raise TypeError("A synchronous engine needs a VaultDatabaseCredentialProvider.")
    if credential_keys is not None and len(credential_keys) != 2:
        raise TypeError("credential_keys must name the user name and the password arguments.")
    user_key, password_key = credential_keys or ("user", _PASSWORD_KEYS.get(dialect.driver, "password"))

    def read() -> DatabaseCredentials:
        if isinstance(provider, AsyncVaultDatabaseCredentialProvider):
            return _await(provider.get())
        return provider.get()

    def open_with(
        dialect: Dialect, cargs: tuple[Any, ...], cparams: dict[str, Any], login: DatabaseCredentials
    ) -> DBAPIConnection:
        cparams[user_key] = login.username
        cparams[password_key] = login.password
        return dialect.connect(*cargs, **cparams)

    def connect(
        dialect: Dialect, record: ConnectionPoolEntry, cargs: tuple[Any, ...], cparams: dict[str, Any]
    ) -> DBAPIConnection:
        login = read()
        try:
            connection = open_with(dialect, cargs, cparams, login)
        except Exception as error:
            if not authentication_failure(error) or not provider.invalidate(login):
                raise
            login = read()
            connection = open_with(dialect, cargs, cparams, login)
        record.info[_LOGIN_KEY] = login
        return connection

    def checkout(dbapi_connection: DBAPIConnection, record: ConnectionPoolEntry, proxy: PoolProxiedConnection) -> None:
        login = record.info.get(_LOGIN_KEY)
        current = provider.peek()
        if not isinstance(login, DatabaseCredentials) or current is None or login.kind is VaultRoleKind.STATIC:
            return
        if current.username != login.username:
            raise exc.DisconnectionError(
                f"The database login {login.username} was replaced by {current.username}; reconnecting."
            )
        if provider.clock.now() >= current.expires_at:
            # The lease ended or the database rejected the login: the vault drops the user, so its sessions go too.
            raise exc.DisconnectionError(f"The lease of the database login {login.username} has ended; reconnecting.")

    event.listen(sync_engine, "do_connect", connect)
    event.listen(sync_engine, "checkout", checkout)
    return engine
