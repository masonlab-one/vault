"""The vault HTTP API (Vault and OpenBao share it): one request description, sent by a sync or an async client."""

from __future__ import annotations

import json
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any
from urllib.parse import quote, urlsplit

import httpx

from .vault_credential_error import VaultCredentialError

if TYPE_CHECKING:
    from .vault_database_options import VaultDatabaseOptions

_MAX_ERROR_LENGTH = 200


class VaultUnreachableError(VaultCredentialError):
    """The vault did not answer: a failed connection or a timeout. Callers see a :class:`VaultCredentialError`."""


@dataclass(frozen=True, slots=True)
class VaultCall:
    """One vault request; ``step`` names it in errors."""

    method: str
    path: str
    token: str | None
    body: dict[str, Any] | None
    step: str


def segments(path: str) -> str:
    """Escapes every segment of a mount path."""
    return "/".join(quote(part, safe="") for part in path.split("/") if part)


class VaultHttp:
    """Builds requests and turns every failure into a :class:`VaultCredentialError` without secrets."""

    def __init__(self, options: VaultDatabaseOptions) -> None:
        self._root = options.address.rstrip("/") + "/v1/"
        parts = urlsplit(options.address)
        self._authority = f"{parts.scheme}://{parts.netloc}"
        self._namespace = options.namespace
        self._timeout = options.request_timeout

    def request(self, client: httpx.Client | httpx.AsyncClient, call: VaultCall) -> httpx.Request:
        """The HTTP request for ``call``."""
        headers: dict[str, str] = {}
        if call.token is not None:
            headers["X-Vault-Token"] = call.token
        if self._namespace and self._namespace.strip():
            headers["X-Vault-Namespace"] = self._namespace
        return client.build_request(
            call.method,
            self._root + call.path,
            headers=headers,
            json=call.body,
            timeout=self._timeout,
        )

    def transport_error(self, call: VaultCall, error: httpx.HTTPError) -> VaultCredentialError:
        """The error for a request that did not get an answer."""
        if isinstance(error, httpx.TimeoutException):
            return VaultUnreachableError(f"The {call.step} at {self._authority} timed out.")
        return VaultUnreachableError(
            f"The {call.step} could not reach the vault at {self._authority}: "
            f"connection failed ({type(error).__name__})."
        )

    def answer(self, call: VaultCall, status: int, content: bytes) -> dict[str, Any]:
        """The JSON body of a successful answer, or the error for a failed one."""
        if 200 <= status < 300:
            if status == 204 or not content.strip():
                return {}
            try:
                parsed = json.loads(content)
            except ValueError:
                parsed = None
            if not isinstance(parsed, dict):
                # The body is never echoed: it could hold a password.
                raise VaultCredentialError(
                    f"The vault answered the {call.step} with a body that is not the expected JSON."
                )
            return parsed
        meaning = {503: " (sealed or in standby)", 403: " (permission denied or the token is no longer valid)"}.get(
            status, ""
        )
        raise VaultCredentialError(
            f"The vault refused the {call.step} at {call.path}: HTTP {status}{meaning}{_errors(content)}.", status
        )


def _errors(content: bytes) -> str:
    try:
        parsed = json.loads(content)
    except ValueError:
        return ""
    errors = parsed.get("errors") if isinstance(parsed, dict) else None
    if not isinstance(errors, list) or not errors:
        return ""
    text = "; ".join(str(e) for e in errors)
    return ": " + (text[:_MAX_ERROR_LENGTH] + "..." if len(text) > _MAX_ERROR_LENGTH else text)
