"""A small JSON client on the standard library, so onebell needs no dependencies."""

from __future__ import annotations

import http.client
import json
import time
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Callable, Mapping
from dataclasses import dataclass
from typing import Any, Protocol

USER_AGENT = "onebell/0.1"
TIMEOUT_SECONDS = 30.0
MAX_RETRY_WAIT_SECONDS = 30.0

TokenProvider = Callable[[], str]


class OneBellError(Exception):
    """A service refused a request or could not be reached. Never contains a token."""

    def __init__(self, message: str, *, status: int | None = None) -> None:
        super().__init__(message)
        self.status = status


@dataclass(frozen=True)
class Response:
    status: int
    headers: Mapping[str, str]
    body: bytes


class Transport(Protocol):
    def __call__(
        self, method: str, url: str, headers: Mapping[str, str], body: bytes | None
    ) -> Response: ...


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    # urllib would resend the Authorization header to whatever host it is pointed at.
    def redirect_request(self, *args: Any, **kwargs: Any) -> None:
        return None


_opener = urllib.request.build_opener(_NoRedirect)


def urllib_transport(
    method: str, url: str, headers: Mapping[str, str], body: bytes | None
) -> Response:
    request = urllib.request.Request(url, data=body, headers=dict(headers), method=method)
    try:
        with _opener.open(request, timeout=TIMEOUT_SECONDS) as reply:
            return Response(reply.status, _lower(reply.headers), reply.read())
    except urllib.error.HTTPError as error:
        with error:
            return Response(error.code, _lower(error.headers), error.read())
    except (urllib.error.URLError, TimeoutError, OSError, http.client.HTTPException) as error:
        host = urllib.parse.urlsplit(url).hostname
        reason = getattr(error, "reason", None) or type(error).__name__
        raise OneBellError(f"could not reach {host}: {reason}") from error


def _lower(headers: Any) -> dict[str, str]:
    return {key.lower(): value for key, value in headers.items()}


class ApiClient:
    """Sends authorised JSON requests, and waits once when a service says to slow down."""

    def __init__(
        self,
        token: str | TokenProvider,
        transport: Transport | None = None,
        sleep: Callable[[float], None] = time.sleep,
    ) -> None:
        self._token = token
        self._transport = transport or urllib_transport
        self._sleep = sleep

    def get(self, url: str, params: Mapping[str, Any] | None = None) -> dict[str, Any]:
        if params:
            url = f"{url}?{urllib.parse.urlencode(params, doseq=True)}"
        return self._send("GET", url, None)

    def post(self, url: str, payload: Mapping[str, Any]) -> dict[str, Any]:
        return self._send("POST", url, json.dumps(payload).encode())

    def _send(self, method: str, url: str, body: bytes | None) -> dict[str, Any]:
        token = self._token if isinstance(self._token, str) else self._token()
        headers = {
            "Authorization": f"Bearer {token}",
            "Accept": "application/json",
            "User-Agent": USER_AGENT,
        }
        if body is not None:
            headers["Content-Type"] = "application/json"
        reply = self._transport(method, url, headers, body)
        if reply.status == 429:
            wait = retry_after(reply.headers)
            if wait > MAX_RETRY_WAIT_SECONDS:
                raise OneBellError(f"rate limited, try again in {wait:.0f} seconds", status=429)
            self._sleep(wait)
            reply = self._transport(method, url, headers, body)
        return read_json(reply)


def retry_after(headers: Mapping[str, str]) -> float:
    try:
        return max(0.0, float(headers.get("retry-after", "1")))
    except ValueError:
        return 1.0


def read_json(reply: Response) -> dict[str, Any]:
    try:
        data = json.loads(reply.body)
    except ValueError:
        data = None
    if not 200 <= reply.status < 300:
        raise OneBellError(_describe(reply.status, data), status=reply.status)
    if not isinstance(data, dict):
        raise OneBellError("the service sent a reply that is not JSON", status=reply.status)
    return data


def _describe(status: int, data: Any) -> str:
    detail = ""
    if isinstance(data, dict):
        error = data.get("error")
        if isinstance(error, dict):
            detail = str(error.get("message") or error.get("code") or "")
        elif error:
            detail = str(data.get("error_description") or error)
    message = f"HTTP {status}"
    if status == 401:
        message += " (sign in again)"
    elif status == 403:
        message += " (a permission is missing)"
    elif status == 429:
        message += " (rate limited)"
    return f"{message}: {detail}" if detail else message
