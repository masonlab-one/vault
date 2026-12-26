"""The database login for synchronous engines."""

from __future__ import annotations

import logging
import threading
from concurrent.futures import Future
from types import TracebackType
from typing import Any, Self

import httpx

from ._http import VaultCall, VaultHttp
from ._lifecycle import Action, CredentialLifecycle, Plan
from ._log import LOGGER
from .clock import Cancellable, Clock
from .database_credentials import DatabaseCredentials
from .system_clock import SystemClock
from .vault_credential_error import VaultCredentialError
from .vault_database_options import VaultDatabaseOptions
from .vault_role_kind import VaultRoleKind

_MAX_WAITS = 3
_KEEPER_POLL = 1.0


class VaultDatabaseCredentialProvider:
    """Reads a database login from the vault's database secrets engine and keeps it fresh; thread-safe.

    Concurrent readers share one vault call. A login past its refresh time keeps being served while a background thread
    renews the lease, issues the next login or re-reads a static role's password; a failed background refresh keeps the
    login until it expires. When a dynamic role's login is replaced by a new user, the old lease is revoked after
    :attr:`VaultDatabaseOptions.retired_pool_drain_time`.

    Use it with :func:`use_vault_credentials` on an :class:`~sqlalchemy.engine.Engine`, or call :meth:`get` yourself.
    For ``create_async_engine`` use :class:`AsyncVaultDatabaseCredentialProvider`.
    """

    def __init__(
        self,
        options: VaultDatabaseOptions,
        *,
        http_client: httpx.Client | None = None,
        clock: Clock | None = None,
        logger: logging.Logger | None = None,
    ) -> None:
        """Creates the provider; no vault call is made until the first read.

        Args:
            options: Where the login comes from.
            http_client: The client for vault calls (for a proxy or client certificate); None creates one that the
                provider closes. ``options.verify`` applies only to a client the provider creates.
            clock: The time source and timer; None uses :class:`SystemClock`.
            logger: Where to log; None uses the ``masonlab_vault_sqlalchemy`` logger.

        Raises:
            ValueError: The options are not usable.
        """
        problems = options.validate()
        if problems:
            raise ValueError("The vault database options are not usable: " + " ".join(problems))
        self._options = options
        self._clock: Clock = clock or SystemClock()
        self._logger = logger or LOGGER
        self._http = VaultHttp(options)
        self._client = http_client or httpx.Client(verify=options.verify)
        self._owns_client = http_client is None
        self._lock = threading.Lock()
        self._state = CredentialLifecycle(options, self._logger)
        self._refreshing: Future[DatabaseCredentials] | None = None
        self._retiring: dict[int, tuple[DatabaseCredentials, Cancellable | None]] = {}
        self._next_key = 0
        self._keeper: Cancellable | None = None
        self._keeping = False
        self._closed = False

    @property
    def options(self) -> VaultDatabaseOptions:
        """The options the provider was created with."""
        return self._options

    @property
    def clock(self) -> Clock:
        """The provider's clock; the times of :class:`DatabaseCredentials` are its values."""
        return self._clock

    @property
    def current(self) -> DatabaseCredentials | None:
        """The login last read, or None before the first read. Makes no vault call."""
        with self._lock:
            return self._state.current

    @property
    def vault_unavailable_since(self) -> float | None:
        """When serving the held login past its planned end began, or None while the vault serves logins.

        Set while the vault cannot be reached and ``serve_held_login_while_vault_unavailable`` is on, in the clock's
        seconds. A health check can report degraded while it is set.
        """
        with self._lock:
            return self._state.unavailable_since

    @property
    def pending_retirements(self) -> int:
        """The number of replaced logins whose lease waits for its drain time to end."""
        with self._lock:
            return len(self._retiring)

    def get(self) -> DatabaseCredentials:
        """The login to use now; blocks only when there is none or it has expired.

        Returns:
            The login.

        Raises:
            VaultCredentialError: The vault could not give a login and no valid one is held.
            RuntimeError: The provider is closed.
        """
        login = self._read(eager=False)
        self._start_keeper()
        return login

    def peek(self) -> DatabaseCredentials | None:
        """The login held now, even an expired one, without waiting; starts a background refresh when one is due.

        Returns:
            The held login, or None before the first read.
        """
        with self._lock:
            if self._closed:
                return self._state.current
            now = self._clock.now()
            held, action = self._state.decide(now, self._refreshing is not None)
            due = action is Action.SERVE_AND_REFRESH or (
                action is Action.WAIT and self._refreshing is None and now >= self._state.retry_not_before
            )
            if due:
                self._spawn(held)
            return held

    def invalidate(self, rejected: DatabaseCredentials) -> bool:
        """The database rejected ``rejected``: the next read goes to the vault (a dynamic role issues a new login).

        Args:
            rejected: The login the database refused.

        Returns:
            True when reading again is worth a retry. False, changing nothing, when the held login was itself read after
            a rejection less than :attr:`VaultDatabaseOptions.invalidation_gap` ago.
        """
        with self._lock:
            return self._state.invalidate(rejected, self._clock.now())

    def close(self) -> None:
        """Stops background work; revokes the leases of replaced logins and, for a dynamic role, of the current login.

        Dispose the engines that use the provider first. Revocation needs
        :attr:`VaultDatabaseOptions.revoke_retired_leases`; a failure is logged.
        """
        with self._lock:
            if self._closed:
                return
            self._closed = True
            if self._keeper is not None:
                self._keeper.cancel()
            retiring = list(self._retiring.values())
            self._retiring.clear()
            current = self._state.current
        for login, handle in retiring:
            if handle is not None:
                handle.cancel()
            self._revoke(login)
        if current is not None and current.kind is VaultRoleKind.DYNAMIC and self._options.revoke_retired_leases:
            self._revoke(current)
        if self._owns_client:
            self._client.close()

    def __enter__(self) -> Self:
        return self

    def __exit__(
        self, exc_type: type[BaseException] | None, exc: BaseException | None, traceback: TracebackType | None
    ) -> None:
        self.close()

    def _read(self, eager: bool) -> DatabaseCredentials:
        result: DatabaseCredentials | None = None
        for _ in range(_MAX_WAITS):
            owner = False
            with self._lock:
                if self._closed:
                    raise RuntimeError("The vault database credential provider is closed.")
                held, action = self._state.decide(self._clock.now(), self._refreshing is not None)
                if held is not None and (action is Action.SERVE or (action is Action.SERVE_AND_REFRESH and not eager)):
                    if action is Action.SERVE_AND_REFRESH:
                        self._spawn(held)
                    return held
                future = self._refreshing
                if future is None:
                    future = self._refreshing = Future()
                    owner = True
            if owner:
                self._refresh(held, future)
            result = future.result()
            if eager:
                return result
        assert result is not None  # noqa: S101  # the loop ran at least once
        return result

    def _spawn(self, held: DatabaseCredentials | None) -> None:
        future: Future[DatabaseCredentials] = Future()
        self._refreshing = future
        threading.Thread(target=self._refresh, args=(held, future), name="vault-login-refresh", daemon=True).start()

    def _refresh(self, held: DatabaseCredentials | None, future: Future[DatabaseCredentials]) -> None:
        with self._lock:
            forced = self._state.reissue
        try:
            fresh = self._run(self._state.fetch(held, forced, self._clock))
        except VaultCredentialError as error:
            with self._lock:
                self._refreshing = None
                try:
                    kept = self._state.failed(held, error, self._clock.now(), forced)
                except VaultCredentialError as failure:
                    future.set_exception(failure)
                    return
            future.set_result(kept)
            return
        except BaseException as error:  # noqa: BLE001  # handed to the waiting reader through the future
            with self._lock:
                self._refreshing = None
            future.set_exception(error)
            return
        with self._lock:
            self._state.succeeded(held, fresh, forced, self._clock.now())
            self._refreshing = None
            retired = self._state.retired_by(held, fresh)
            if retired is not None:
                self._retire(retired, fresh)
        future.set_result(fresh)

    def _retire(self, login: DatabaseCredentials, replacement: DatabaseCredentials) -> None:
        drain = self._options.retired_pool_drain_time
        self._logger.info(
            "Switched to the database login %s; connections of %s are drained for %.0f s and its lease then revoked",
            replacement.username,
            login.username,
            drain,
        )
        if self._closed:
            return
        key = self._next_key
        self._next_key += 1
        self._retiring[key] = (login, None)
        handle = self._clock.call_later(drain, lambda: self._revoke_retired(key))
        if key in self._retiring:
            self._retiring[key] = (login, handle)

    def _revoke_retired(self, key: int) -> None:
        with self._lock:
            entry = self._retiring.pop(key, None)
        if entry is not None:
            self._revoke(entry[0])

    def _revoke(self, login: DatabaseCredentials) -> None:
        with self._lock:
            call = self._state.revoke_call(login)
        if call is None:
            return
        try:
            self._send(call)
        except Exception as error:  # noqa: BLE001  # a timer must never raise
            self._logger.warning(
                "Revoking the lease of the retired database login %s failed: %s", login.username, error
            )
            return
        self._logger.debug("Revoked the lease of the retired database login %s", login.username)

    def _start_keeper(self) -> None:
        if not self._options.keep_login_fresh:
            return
        with self._lock:
            if self._keeping or self._closed:
                return
            self._keeping = True
        self._schedule_keeper()

    def _schedule_keeper(self) -> None:
        with self._lock:
            if self._closed:
                return
            held = self._state.current
            now = self._clock.now()
            delay = _KEEPER_POLL if held is None else max(held.refresh_at - now, _KEEPER_POLL)
            if held is not None and now < self._state.retry_not_before:
                delay = max(self._state.retry_not_before - now, _KEEPER_POLL)
            self._keeper = self._clock.call_later(delay, self._keep_fresh)

    def _keep_fresh(self) -> None:
        try:
            self._read(eager=self._is_due())
        except Exception as error:  # noqa: BLE001  # a timer must never raise
            self._logger.debug("Keeping the database login fresh failed: %s", error)
        self._schedule_keeper()

    def _is_due(self) -> bool:
        with self._lock:
            held = self._state.current
            return held is None or self._clock.now() >= held.refresh_at

    def _run(self, plan: Plan) -> DatabaseCredentials:
        try:
            call = next(plan)
            while True:
                try:
                    answer = self._send(call)
                except VaultCredentialError as error:
                    call = plan.throw(error)
                else:
                    call = plan.send(answer)
        except StopIteration as stop:
            result: DatabaseCredentials = stop.value
            return result

    def _send(self, call: VaultCall) -> dict[str, Any]:
        request = self._http.request(self._client, call)
        try:
            response = self._client.send(request)
        except httpx.HTTPError as error:
            raise self._http.transport_error(call, error) from None
        return self._http.answer(call, response.status_code, response.content)
