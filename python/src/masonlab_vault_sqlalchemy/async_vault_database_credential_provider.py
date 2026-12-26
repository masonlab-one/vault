"""The database login for asyncio engines."""

from __future__ import annotations

import asyncio
import contextlib
import logging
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


class AsyncVaultDatabaseCredentialProvider:
    """Reads a database login from the vault's database secrets engine and keeps it fresh, on one event loop.

    The asyncio counterpart of :class:`VaultDatabaseCredentialProvider`, with the same behaviour: concurrent readers
    share one vault call, a login past its refresh time keeps being served while a task refreshes it, and a replaced
    dynamic login's lease is revoked after the drain time. Use it from the event loop that first reads a login; it is
    not thread-safe.

    Use it with :func:`use_vault_credentials` on an :class:`~sqlalchemy.ext.asyncio.AsyncEngine`.
    """

    def __init__(
        self,
        options: VaultDatabaseOptions,
        *,
        http_client: httpx.AsyncClient | None = None,
        clock: Clock | None = None,
        logger: logging.Logger | None = None,
    ) -> None:
        """Creates the provider; no vault call is made until the first read.

        Args:
            options: Where the login comes from.
            http_client: The client for vault calls; None creates one that the provider closes.
                ``options.verify`` applies only to a client the provider creates.
            clock: The time source and timer; None uses :class:`SystemClock`. Its callbacks may run on any thread.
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
        self._client = http_client or httpx.AsyncClient(verify=options.verify)
        self._owns_client = http_client is None
        self._state = CredentialLifecycle(options, self._logger)
        self._loop: asyncio.AbstractEventLoop | None = None
        self._refreshing: asyncio.Task[DatabaseCredentials] | None = None
        self._tasks: set[asyncio.Task[Any]] = set()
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
        return self._state.current

    @property
    def vault_unavailable_since(self) -> float | None:
        """When serving the held login past its planned end began, or None while the vault serves logins.

        Set while the vault cannot be reached and ``serve_held_login_while_vault_unavailable`` is on, in the clock's
        seconds. A health check can report degraded while it is set.
        """
        return self._state.unavailable_since

    @property
    def pending_retirements(self) -> int:
        """The number of replaced logins whose lease waits for its drain time to end."""
        return len(self._retiring)

    async def get(self) -> DatabaseCredentials:
        """The login to use now; waits only when there is none or it has expired.

        Returns:
            The login.

        Raises:
            VaultCredentialError: The vault could not give a login and no valid one is held.
            RuntimeError: The provider is closed, or used from a second event loop.
        """
        self._bind_loop()
        login = await self._read(eager=False)
        self._start_keeper()
        return login

    def peek(self) -> DatabaseCredentials | None:
        """The login held now, even an expired one, without waiting; starts a background refresh when one is due.

        Call it from the provider's event loop thread (a pool checkout of an async engine runs there).

        Returns:
            The held login, or None before the first read.
        """
        if self._closed:
            return self._state.current
        now = self._clock.now()
        held, action = self._state.decide(now, self._refreshing is not None)
        due = action is Action.SERVE_AND_REFRESH or (
            action is Action.WAIT and self._refreshing is None and now >= self._state.retry_not_before
        )
        if due and self._loop is not None and _running_loop() is self._loop:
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
        return self._state.invalidate(rejected, self._clock.now())

    async def aclose(self) -> None:
        """Stops background work; revokes the leases of replaced logins and, for a dynamic role, of the current login.

        Dispose the engines that use the provider first. Revocation needs
        :attr:`VaultDatabaseOptions.revoke_retired_leases`; a failure is logged.
        """
        if self._closed:
            return
        self._closed = True
        if self._keeper is not None:
            self._keeper.cancel()
        retiring = list(self._retiring.values())
        self._retiring.clear()
        for task in list(self._tasks):
            task.cancel()
        for task in list(self._tasks):
            with contextlib.suppress(BaseException):
                await task
        current = self._state.current
        for login, handle in retiring:
            if handle is not None:
                handle.cancel()
            await self._revoke(login)
        if current is not None and current.kind is VaultRoleKind.DYNAMIC and self._options.revoke_retired_leases:
            await self._revoke(current)
        if self._owns_client:
            await self._client.aclose()

    async def __aenter__(self) -> Self:
        return self

    async def __aexit__(
        self, exc_type: type[BaseException] | None, exc: BaseException | None, traceback: TracebackType | None
    ) -> None:
        await self.aclose()

    def _bind_loop(self) -> None:
        loop = asyncio.get_running_loop()
        if self._loop is None:
            self._loop = loop
        elif self._loop is not loop:
            raise RuntimeError("An AsyncVaultDatabaseCredentialProvider is used from one event loop only.")

    async def _read(self, eager: bool) -> DatabaseCredentials:
        result: DatabaseCredentials | None = None
        for _ in range(_MAX_WAITS):
            if self._closed:
                raise RuntimeError("The vault database credential provider is closed.")
            held, action = self._state.decide(self._clock.now(), self._refreshing is not None)
            if held is not None and (action is Action.SERVE or (action is Action.SERVE_AND_REFRESH and not eager)):
                if action is Action.SERVE_AND_REFRESH:
                    self._spawn(held)
                return held
            task = self._refreshing or self._spawn(held)
            result = await asyncio.shield(task)
            if eager:
                return result
        assert result is not None  # noqa: S101  # the loop ran at least once
        return result

    def _spawn(self, held: DatabaseCredentials | None) -> asyncio.Task[DatabaseCredentials]:
        task = self._track(self._refresh(held))
        self._refreshing = task
        return task

    def _track(self, coroutine: Any) -> asyncio.Task[Any]:  # noqa: ANN401
        assert self._loop is not None  # noqa: S101  # bound by the first read
        task = self._loop.create_task(coroutine)
        self._tasks.add(task)
        task.add_done_callback(self._forget)
        return task

    def _forget(self, task: asyncio.Task[Any]) -> None:
        self._tasks.discard(task)
        if not task.cancelled():
            task.exception()  # A background refresh nobody awaits must not warn "never retrieved".

    async def _refresh(self, held: DatabaseCredentials | None) -> DatabaseCredentials:
        forced = self._state.reissue
        try:
            fresh = await self._run(self._state.fetch(held, forced, self._clock))
        except VaultCredentialError as error:
            self._refreshing = None
            return self._state.failed(held, error, self._clock.now(), forced)
        except BaseException:
            self._refreshing = None
            raise
        self._state.succeeded(held, fresh, forced, self._clock.now())
        self._refreshing = None
        retired = self._state.retired_by(held, fresh)
        if retired is not None:
            self._retire(retired, fresh)
        return fresh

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
        self._retiring[key] = (login, self._clock.call_later(drain, lambda: self._on_loop(self._revoke_retired, key)))

    def _on_loop(self, callback: Any, *args: Any) -> None:  # noqa: ANN401
        loop = self._loop
        if loop is None or loop.is_closed():
            return
        with contextlib.suppress(RuntimeError):  # The loop closed meanwhile.
            loop.call_soon_threadsafe(callback, *args)

    def _revoke_retired(self, key: int) -> None:
        entry = self._retiring.pop(key, None)
        if entry is not None and not self._closed:
            self._track(self._revoke(entry[0]))

    async def _revoke(self, login: DatabaseCredentials) -> None:
        call = self._state.revoke_call(login)
        if call is None:
            return
        try:
            await self._send(call)
        except Exception as error:  # noqa: BLE001  # a background task must never fail
            self._logger.warning(
                "Revoking the lease of the retired database login %s failed: %s", login.username, error
            )
            return
        self._logger.debug("Revoked the lease of the retired database login %s", login.username)

    def _start_keeper(self) -> None:
        if not self._options.keep_login_fresh or self._keeping or self._closed:
            return
        self._keeping = True
        self._schedule_keeper()

    def _schedule_keeper(self) -> None:
        if self._closed:
            return
        held = self._state.current
        now = self._clock.now()
        delay = _KEEPER_POLL if held is None else max(held.refresh_at - now, _KEEPER_POLL)
        if held is not None and now < self._state.retry_not_before:
            delay = max(self._state.retry_not_before - now, _KEEPER_POLL)
        self._keeper = self._clock.call_later(delay, lambda: self._on_loop(self._start_keep_fresh))

    def _start_keep_fresh(self) -> None:
        if not self._closed:
            self._track(self._keep_fresh())

    async def _keep_fresh(self) -> None:
        held = self._state.current
        due = held is None or self._clock.now() >= held.refresh_at
        try:
            await self._read(eager=due)
        except Exception as error:  # noqa: BLE001  # a background task must never fail
            self._logger.debug("Keeping the database login fresh failed: %s", error)
        self._schedule_keeper()

    async def _run(self, plan: Plan) -> DatabaseCredentials:
        try:
            call = next(plan)
            while True:
                try:
                    answer = await self._send(call)
                except VaultCredentialError as error:
                    call = plan.throw(error)
                else:
                    call = plan.send(answer)
        except StopIteration as stop:
            result: DatabaseCredentials = stop.value
            return result

    async def _send(self, call: VaultCall) -> dict[str, Any]:
        request = self._http.request(self._client, call)
        try:
            response = await self._client.send(request)
        except httpx.HTTPError as error:
            raise self._http.transport_error(call, error) from None
        return self._http.answer(call, response.status_code, response.content)


def _running_loop() -> asyncio.AbstractEventLoop | None:
    try:
        return asyncio.get_running_loop()
    except RuntimeError:
        return None
