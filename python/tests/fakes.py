"""Test doubles: a controllable clock and an in-process vault HTTP API."""

from __future__ import annotations

import itertools
import json
import threading
from collections.abc import Callable
from dataclasses import dataclass, field
from typing import Any

import httpx


@dataclass
class _Scheduled:
    due: float
    callback: Callable[[], None]
    cancelled: bool = False

    def cancel(self) -> None:
        self.cancelled = True


class FakeClock:
    """A clock that moves only when told; timers run in the caller's thread on advance()."""

    def __init__(self, start: float = 1000.0) -> None:
        self._now = start
        self._timers: list[_Scheduled] = []
        self._lock = threading.Lock()

    def now(self) -> float:
        return self._now

    def call_later(self, delay: float, callback: Callable[[], None]) -> _Scheduled:
        timer = _Scheduled(self._now + max(delay, 0.0), callback)
        with self._lock:
            self._timers.append(timer)
        return timer

    @property
    def pending(self) -> int:
        with self._lock:
            return sum(1 for t in self._timers if not t.cancelled)

    def advance(self, seconds: float) -> None:
        target = self._now + seconds
        while True:
            with self._lock:
                due = sorted((t for t in self._timers if not t.cancelled and t.due <= target), key=lambda t: t.due)
                if not due:
                    break
                timer = due[0]
                self._timers.remove(timer)
            self._now = max(self._now, timer.due)
            timer.callback()
        self._now = target


@dataclass
class Lease:
    username: str
    password: str
    role: str
    expires_at: float
    max_end: float
    revoked: bool = False


@dataclass
class FakeVault:
    """The vault HTTP API (token, AppRole, database static and dynamic creds, leases), answered in process."""

    clock: FakeClock
    root_token: str = "root-token"
    static_ttl: int = 3600
    lease_ttl: int = 600
    lease_max_ttl: int = 1800
    token_ttl: int = 0
    token_renewable: bool = False
    token_max_ttl: int = 0
    role_id: str = "role-id-1"
    secret_id: str = "secret-id-1"
    lookup_allowed: bool = True
    calls: list[tuple[str, str]] = field(default_factory=list)
    failures: dict[str, list[int]] = field(default_factory=dict)
    unreachable: bool = False
    gate: threading.Event | None = None
    leases: dict[str, Lease] = field(default_factory=dict)
    tokens: dict[str, float | None] = field(default_factory=dict)
    created: dict[str, float] = field(default_factory=dict)
    static_passwords: dict[str, str] = field(default_factory=dict)
    namespaces: list[str | None] = field(default_factory=list)
    _serial: itertools.count[int] = field(default_factory=lambda: itertools.count(1))

    def __post_init__(self) -> None:
        self.tokens[self.root_token] = None if self.token_ttl == 0 else self.clock.now() + self.token_ttl

    # --- test helpers -------------------------------------------------------------------------------------------
    def count(self, method: str, path: str) -> int:
        return sum(1 for c in self.calls if c == (method, path))

    def fail(self, path: str, *statuses: int) -> None:
        self.failures.setdefault(path, []).extend(statuses)

    def rotate(self, role: str) -> str:
        self.static_passwords[role] = f"pw-{role}-{next(self._serial)}"
        return self.static_passwords[role]

    def transport(self) -> httpx.MockTransport:
        return httpx.MockTransport(self.handle)

    def sync_client(self) -> httpx.Client:
        return httpx.Client(transport=self.transport())

    def async_client(self) -> httpx.AsyncClient:
        return httpx.AsyncClient(transport=self.transport())

    # --- the API ------------------------------------------------------------------------------------------------
    def handle(self, request: httpx.Request) -> httpx.Response:
        if self.gate is not None:
            self.gate.wait(5)
        path = request.url.path.removeprefix("/v1/")
        self.calls.append((request.method, path))
        self.namespaces.append(request.headers.get("X-Vault-Namespace"))
        if self.unreachable:
            raise httpx.ConnectError("refused", request=request)
        queued = self.failures.get(path)
        if queued:
            return _error(queued.pop(0), "injected failure")
        body: dict[str, Any] = json.loads(request.content) if request.content else {}
        token = request.headers.get("X-Vault-Token")
        if path.endswith("/login"):
            return self._login(path, body)
        if not self._valid(token):
            return _error(403, "permission denied")
        assert token is not None
        if path == "auth/token/lookup-self":
            if not self.lookup_allowed:
                return _error(403, "permission denied")
            end = self.tokens[token]
            ttl = 0 if end is None else int(end - self.clock.now())
            return _json({"data": {"ttl": ttl, "renewable": self.token_renewable}})
        if path == "auth/token/renew-self":
            return self._renew_token(token)
        if path.startswith("database/static-creds/"):
            role = path.rsplit("/", 1)[1]
            password = self.static_passwords.setdefault(role, f"pw-{role}-0")
            data = {"username": role, "password": password, "ttl": self.static_ttl, "rotation_period": 86400}
            return _json({"data": data, "lease_id": "", "lease_duration": 0, "renewable": False})
        if path.startswith("database/creds/"):
            role = path.rsplit("/", 1)[1]
            n = next(self._serial)
            lease_id = f"database/creds/{role}/lease-{n}"
            now = self.clock.now()
            lease = Lease(f"v-{role}-{n}", f"pw-dyn-{n}", role, now + self.lease_ttl, now + self.lease_max_ttl)
            self.leases[lease_id] = lease
            data = {"username": lease.username, "password": lease.password}
            return _json({"data": data, "lease_id": lease_id, "lease_duration": self.lease_ttl, "renewable": True})
        if path == "sys/leases/renew":
            renewing = self.leases.get(body["lease_id"])
            if renewing is None or renewing.revoked or renewing.expires_at <= self.clock.now():
                return _error(400, "lease not found")
            now = self.clock.now()
            granted = int(min(body.get("increment") or self.lease_ttl, renewing.max_end - now))
            renewing.expires_at = now + granted
            return _json({"lease_id": body["lease_id"], "lease_duration": granted, "renewable": True})
        if path == "sys/leases/revoke":
            if body["lease_id"] in self.leases:
                self.leases[body["lease_id"]].revoked = True
            return httpx.Response(204)
        return _error(404, "no handler")

    def revoked(self) -> list[str]:
        return [lease.username for lease in self.leases.values() if lease.revoked]

    def _valid(self, token: str | None) -> bool:
        if token is None or token not in self.tokens:
            return False
        end = self.tokens[token]
        return end is None or self.clock.now() < end

    def _login(self, path: str, body: dict[str, Any]) -> httpx.Response:
        if path == "auth/approle/login":
            if body.get("role_id") != self.role_id or body.get("secret_id") != self.secret_id:
                return _error(400, "invalid role or secret ID")
        elif path == "auth/kubernetes/login":
            if body.get("role") != "app" or not body.get("jwt"):
                return _error(403, "permission denied")
        else:
            return _error(404, "no handler")
        token = f"token-{next(self._serial)}"
        self.tokens[token] = None if self.token_ttl == 0 else self.clock.now() + self.token_ttl
        self.created[token] = self.clock.now()
        auth = {"client_token": token, "lease_duration": self.token_ttl, "renewable": self.token_renewable}
        return _json({"auth": auth})

    def _renew_token(self, token: str) -> httpx.Response:
        end = self.tokens[token]
        if end is None or not self.token_renewable:
            return _error(400, "lease is not renewable")
        now = self.clock.now()
        created = self.created.get(token, now)
        cap = created + self.token_max_ttl if self.token_max_ttl else now + self.token_ttl
        new_end = min(now + self.token_ttl, cap)
        self.tokens[token] = new_end
        return _json({"auth": {"client_token": token, "lease_duration": int(new_end - now), "renewable": True}})


def _json(body: dict[str, Any]) -> httpx.Response:
    return httpx.Response(200, json=body)


def _error(status: int, message: str) -> httpx.Response:
    return httpx.Response(status, json={"errors": [message]})
