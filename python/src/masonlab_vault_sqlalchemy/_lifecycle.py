"""The login state shared by the sync and the async provider, and the vault calls a refresh makes, without I/O.

The providers hold a lock around every method here except :meth:`CredentialLifecycle.fetch`, which only one refresh at a
time runs; it yields :class:`VaultCall` values and receives the vault's JSON answers (or a thrown
:class:`VaultCredentialError`), so the same steps drive an ``httpx.Client`` and an ``httpx.AsyncClient``.
"""

from __future__ import annotations

import dataclasses
import logging
import os
from collections.abc import Generator
from dataclasses import dataclass
from enum import Enum
from typing import Any
from urllib.parse import quote

from ._http import VaultCall, VaultUnreachableError, segments
from .app_role_auth import AppRoleAuth
from .clock import Clock
from .database_credentials import DatabaseCredentials
from .kubernetes_auth import KubernetesAuth
from .token_auth import TokenAuth
from .vault_credential_error import VaultCredentialError
from .vault_database_options import VaultDatabaseOptions
from .vault_role_kind import VaultRoleKind

Plan = Generator[VaultCall, dict[str, Any], DatabaseCredentials]


@dataclass(frozen=True, slots=True)
class VaultToken:
    """A vault token with the times it is renewed and stops working; ``expires_at`` None for a token without a TTL."""

    value: str = dataclasses.field(repr=False)
    renewable: bool
    expires_at: float | None
    refresh_at: float | None


class Action(Enum):
    """What a read does with the held login."""

    SERVE = 1
    SERVE_AND_REFRESH = 2
    WAIT = 3


class CredentialLifecycle:
    """Holds the current login and decides when to read, renew or re-issue it."""

    def __init__(self, options: VaultDatabaseOptions, logger: logging.Logger) -> None:
        self.options = options
        self.logger = logger
        self.current: DatabaseCredentials | None = None
        self.reissue = False
        self.from_rejection = False
        self.retry_not_before = float("-inf")
        self.unavailable_since: float | None = None
        """When the held login started being served past its end because the vault could not be reached."""
        self.token: VaultToken | None = None
        self.issuing_token: str | None = None

    def decide(self, now: float, refreshing: bool) -> tuple[DatabaseCredentials | None, Action]:
        """What a read at ``now`` does: serve the held login, serve it and refresh in the background, or wait."""
        held = self.current
        if held is not None and (now < held.expires_at or (self.unavailable_since is not None and not self.reissue)):
            if now >= held.refresh_at and not refreshing and now >= self.retry_not_before:
                return held, Action.SERVE_AND_REFRESH
            return held, Action.SERVE
        return held, Action.WAIT

    def invalidate(self, rejected: DatabaseCredentials, now: float) -> bool:
        """The database rejected ``rejected``: the next read goes to the vault.

        Returns:
            True when a read is worth retrying: a newer login is held or one will be read. False, changing nothing, when
            the held login was itself read after a rejection less than the invalidation gap ago.
        """
        held = self.current
        if held is None:
            return False
        if held.username != rejected.username or held.password != rejected.password:
            return True
        if self.reissue:
            return True
        if self.from_rejection and now - held.issued_at < self.options.invalidation_gap:
            return False
        self.reissue = True
        self.current = dataclasses.replace(held, refresh_at=now, expires_at=now)
        self.logger.info(
            "The database rejected the password of the database login %s; reading the login from the vault again",
            held.username,
        )
        return True

    def succeeded(self, held: DatabaseCredentials | None, fresh: DatabaseCredentials, forced: bool, now: float) -> None:
        """Stores a login a refresh read; a rejection seen while a plain refresh ran keeps the next read forced."""
        self.retry_not_before = float("-inf")
        if self.unavailable_since is not None:
            self.logger.info(
                "The vault answered again after %.0f s; the database login %s replaces the one held during the outage",
                now - self.unavailable_since,
                fresh.username,
            )
            self.unavailable_since = None
        if self.reissue and not forced:
            self.current = dataclasses.replace(fresh, refresh_at=now, expires_at=now)
            return
        self.current = fresh
        self.reissue = False
        self.from_rejection = forced
        if held is not None and held.username == fresh.username and held.password != fresh.password:
            self.logger.info("The vault rotated the password of the database login %s", fresh.username)
        self.logger.debug(
            "Read the %s database login %s (refresh in %.0f s, expires in %.0f s)",
            fresh.kind.value,
            fresh.username,
            fresh.refresh_at - now,
            fresh.expires_at - now,
        )

    def failed(
        self, held: DatabaseCredentials | None, error: VaultCredentialError, now: float, forced: bool
    ) -> DatabaseCredentials:
        """A refresh failed: keeps ``held`` while it is valid, otherwise raises ``error``.

        With ``serve_held_login_while_vault_unavailable``, ``held`` is also kept past its end while the vault cannot be
        reached, unless the database rejected it.
        """
        self.retry_not_before = now + self.options.failure_retry_delay
        if held is not None and now < held.expires_at:
            self.logger.warning(
                "Refreshing the database login %s failed, keeping it for %.0f s: %s",
                held.username,
                held.expires_at - now,
                error,
            )
            return held
        since = self.unavailable_since
        if (
            held is not None
            and not forced
            and self.options.serve_held_login_while_vault_unavailable
            and _is_unavailable(error)
        ):
            if since is None:
                self.unavailable_since = now
                self.logger.warning(
                    "The vault cannot be reached; serving the database login %s past its planned end until the vault "
                    "answers or the database rejects it: %s",
                    held.username,
                    error,
                )
            else:
                self.logger.debug(
                    "The vault still cannot be reached after %.0f s; still serving the database login %s: %s",
                    now - since,
                    held.username,
                    error,
                )
            return held
        if since is not None:
            self.unavailable_since = None
            self.logger.warning("Stopped serving the held database login: %s", error)
        self.logger.error("Reading the database login from the vault failed: %s", error)
        raise error

    def retired_by(self, held: DatabaseCredentials | None, fresh: DatabaseCredentials) -> DatabaseCredentials | None:
        """The login ``fresh`` replaces whose lease is revoked after the drain time, if any."""
        if held is None or held.lease_id is None or held.username == fresh.username:
            return None
        if not self.options.revoke_retired_leases:
            return None
        return held

    def revoke_call(self, login: DatabaseCredentials) -> VaultCall | None:
        """The call that revokes ``login``'s lease, or None when it has none or no token is held."""
        token = self.token
        if login.lease_id is None or token is None:
            return None
        return VaultCall("PUT", "sys/leases/revoke", token.value, {"lease_id": login.lease_id}, "lease revocation")

    def fetch(self, held: DatabaseCredentials | None, forced: bool, clock: Clock) -> Plan:
        """The vault calls of one refresh: sign in if needed, renew the lease, or read a login."""
        options = self.options
        signed_in = yield from self._ensure_token(clock, force=False)
        if (
            options.role_kind is VaultRoleKind.DYNAMIC
            and not forced
            and held is not None
            and held.lease_id is not None
            and held.renewable
            and clock.now() < held.expires_at
            and self.issuing_token == signed_in.value
        ):
            renewed = yield from self._try_renew(signed_in, held, held.lease_id, clock)
            if renewed is not None:
                return renewed

        try:
            answer = yield self._read_call(signed_in)
        except VaultCredentialError as error:
            if error.status_code != 403:
                raise
            # A revoked or expired token: sign in again once.
            self.logger.debug("The vault refused the cached token; signing in again")
            signed_in = yield from self._ensure_token(clock, force=True)
            answer = yield self._read_call(signed_in)

        is_static = options.role_kind is VaultRoleKind.STATIC
        data = answer.get("data")
        username = data.get("username") if isinstance(data, dict) else None
        password = data.get("password") if isinstance(data, dict) else None
        if not isinstance(username, str) or not username or not isinstance(password, str) or not password:
            raise VaultCredentialError(f"The vault holds no database login at {self._creds_path()}.")
        ttl = data.get("ttl") if isinstance(data, dict) else None
        duration = float(_number(ttl) if is_static else _number(answer.get("lease_duration")))
        lease_id = answer.get("lease_id") if isinstance(answer.get("lease_id"), str) else None
        fresh = self._time(
            username, password, lease_id or None, bool(answer.get("renewable")), duration, signed_in, clock.now()
        )
        if not is_static:
            self.issuing_token = signed_in.value
            self.logger.info(
                "The vault issued the database login %s (lease %.0f s, refresh in %.0f s)",
                fresh.username,
                fresh.lease_duration,
                fresh.refresh_at - fresh.issued_at,
            )
        return fresh

    def _creds_path(self) -> str:
        kind = "static-creds" if self.options.role_kind is VaultRoleKind.STATIC else "creds"
        return f"{segments(self.options.mount)}/{kind}/{quote(self.options.role, safe='')}"

    def _read_call(self, token: VaultToken) -> VaultCall:
        return VaultCall("GET", self._creds_path(), token.value, None, "database credentials read")

    def _try_renew(
        self,
        signed_in: VaultToken,
        held: DatabaseCredentials,
        lease_id: str,
        clock: Clock,
    ) -> Generator[VaultCall, dict[str, Any], DatabaseCredentials | None]:
        body = {"lease_id": lease_id, "increment": int(held.lease_duration)}
        try:
            answer = yield VaultCall("PUT", "sys/leases/renew", signed_in.value, body, "lease renewal")
        except VaultCredentialError as error:
            self.logger.debug("Renewing the lease of %s failed, issuing a new login: %s", held.username, error)
            return None
        granted = float(_number(answer.get("lease_duration")))
        if granted < held.lease_duration:
            # The role's max TTL caps the lease: issue the next login while this one still works.
            self.logger.info(
                "The lease of the database login %s reached its maximum TTL (%.0f s granted); issuing a new login",
                held.username,
                granted,
            )
            return None
        self.logger.debug("Renewed the lease of the database login %s for %.0f s", held.username, granted)
        return self._time(held.username, held.password, lease_id, held.renewable, granted, signed_in, clock.now())

    def _time(
        self,
        username: str,
        password: str,
        lease_id: str | None,
        renewable: bool,
        duration: float,
        signed_in: VaultToken,
        now: float,
    ) -> DatabaseCredentials:
        options = self.options
        if options.role_kind is VaultRoleKind.STATIC:
            # The password stays valid until the vault's next rotation; re-read a little after it, and at least every
            # recheck interval so a rotation made by hand is seen.
            rotation = now + max(duration, 0.0) + options.rotation_grace
            recheck = now + options.static_recheck_interval
            return DatabaseCredentials(
                kind=VaultRoleKind.STATIC,
                username=username,
                password=password,
                lease_id=None,
                renewable=False,
                lease_duration=duration,
                issued_at=now,
                refresh_at=min(rotation, recheck),
                expires_at=rotation,
            )
        # A lease dies with the token that created it, so the token's expiry bounds it too.
        end = now + duration
        if signed_in.expires_at is not None and signed_in.expires_at < end:
            end = signed_in.expires_at
        return DatabaseCredentials(
            kind=VaultRoleKind.DYNAMIC,
            username=username,
            password=password,
            lease_id=lease_id,
            renewable=renewable,
            lease_duration=duration,
            issued_at=now,
            refresh_at=now + (end - now) * options.refresh_ratio,
            expires_at=end,
        )

    def _ensure_token(
        self,
        clock: Clock,
        force: bool,
    ) -> Generator[VaultCall, dict[str, Any], VaultToken]:
        held = self.token
        now = clock.now()
        if not force and held is not None and (held.refresh_at is None or now < held.refresh_at):
            return held
        if not force and held is not None and held.renewable and held.expires_at is not None and now < held.expires_at:
            try:
                answer = yield VaultCall("POST", "auth/token/renew-self", held.value, {}, "token renewal")
                auth = _section(answer, "auth")
                ttl = _seconds(auth.get("lease_duration"))
                now = clock.now()
                if ttl is None or now + ttl > held.expires_at:
                    self.logger.debug("Renewed the vault token (TTL %s s)", ttl)
                    return self._remember(held.value, bool(auth.get("renewable")), ttl, now)
                # The token's max TTL is reached: sign in again below.
            except VaultCredentialError:
                pass  # Sign in again below.

        value, renewable, ttl = yield from self._login()
        self.logger.debug("Signed in to the vault (token TTL %s s)", ttl)
        return self._remember(value, renewable, ttl, clock.now())

    def _remember(self, value: str, renewable: bool, ttl: float | None, now: float) -> VaultToken:
        if ttl is not None and ttl > 0:
            token = VaultToken(value, renewable, now + ttl, now + ttl * self.options.refresh_ratio)
        else:
            token = VaultToken(value, renewable, None, None)
        self.token = token
        return token

    def _login(self) -> Generator[VaultCall, dict[str, Any], tuple[str, bool, float | None]]:
        auth = self.options.auth
        if isinstance(auth, TokenAuth):
            token = (
                auth.token.strip() if auth.token and auth.token.strip() else _read_file(auth.token_file, "token file")
            )
            try:
                answer = yield VaultCall("GET", "auth/token/lookup-self", token, None, "token lookup")
            except VaultCredentialError as error:
                if error.status_code != 403:
                    raise
                # A policy without lookup-self: use the token as it is, without renewing it.
                return token, False, None
            data = _section(answer, "data")
            return token, bool(data.get("renewable")), _seconds(data.get("ttl"))
        if isinstance(auth, AppRoleAuth):
            secret_id = auth.secret_id or _read_file(auth.secret_id_file, "secret ID file")
            body: dict[str, Any] = {"role_id": auth.role_id, "secret_id": secret_id}
            return (yield from self._login_with(auth.mount, body, "AppRole login"))
        if isinstance(auth, KubernetesAuth):
            jwt = _read_file(auth.token_file, "Kubernetes service account token file")
            return (yield from self._login_with(auth.mount, {"role": auth.role, "jwt": jwt}, "Kubernetes login"))
        raise VaultCredentialError(f"{type(auth).__name__} is not a supported auth method.")

    def _login_with(
        self, mount: str, body: dict[str, Any], step: str
    ) -> Generator[VaultCall, dict[str, Any], tuple[str, bool, float | None]]:
        answer = yield VaultCall("POST", f"auth/{segments(mount)}/login", None, body, step)
        auth = answer.get("auth")
        token = auth.get("client_token") if isinstance(auth, dict) else None
        if not isinstance(auth, dict) or not isinstance(token, str) or not token:
            raise VaultCredentialError(f"The vault answered the {step} without a token.")
        return token, bool(auth.get("renewable")), _seconds(auth.get("lease_duration"))


def _is_unavailable(error: VaultCredentialError) -> bool:
    """The vault did not answer, or answered that it cannot serve now (5xx); a refusal (4xx) is not an outage."""
    return isinstance(error, VaultUnreachableError) or (error.status_code is not None and error.status_code >= 500)


def _section(answer: dict[str, Any], name: str) -> dict[str, Any]:
    value = answer.get(name)
    return value if isinstance(value, dict) else {}


def _number(value: object) -> float:
    if isinstance(value, bool) or not isinstance(value, int | float):
        return 0.0
    return float(value)


def _seconds(value: object) -> float | None:
    number = _number(value)
    return number if number > 0 else None


def _read_file(path: str | os.PathLike[str] | None, what: str) -> str:
    if path is None:
        raise VaultCredentialError(f"No {what} is set.")
    try:
        with open(path, encoding="utf-8") as file:
            value = file.read().strip()
    except OSError as error:
        raise VaultCredentialError(f"The {what} {os.fspath(path)} cannot be read ({type(error).__name__}).") from error
    if not value:
        raise VaultCredentialError(f"The {what} {os.fspath(path)} is empty.")
    return value
