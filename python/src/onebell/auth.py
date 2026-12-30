"""Sign-in and token storage.

Tokens are kept in one JSON file that only your user account can read. The Python and .NET
versions of onebell share the file, so you sign in once for both.
"""

from __future__ import annotations

import base64
import hashlib
import json
import os
import secrets
import sys
import tempfile
import time
import urllib.parse
from collections.abc import Callable, Sequence
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from threading import Lock
from typing import Any

from .http import USER_AGENT, OneBellError, Response, Transport, read_json, urllib_transport
from .sources import (
    GmailSource,
    OutlookSource,
    SharePointSource,
    SlackSource,
    Source,
    TeamsSource,
)

Account = dict[str, Any]

GOOGLE_AUTH_URL = "https://accounts.google.com/o/oauth2/v2/auth"
GOOGLE_TOKEN_URL = "https://oauth2.googleapis.com/token"
GMAIL_SCOPE = "https://www.googleapis.com/auth/gmail.readonly"
MICROSOFT_LOGIN = "https://login.microsoftonline.com"
MICROSOFT_SCOPES = {
    "outlook": ["Mail.Read"],
    "teams": ["Chat.Read"],
    "sharepoint": ["Files.Read.All"],
}
EXPIRY_MARGIN_SECONDS = 120
LOGIN_TIMEOUT_SECONDS = 300


def default_path() -> Path:
    override = os.environ.get("ONEBELL_CREDENTIALS")
    if override:
        return Path(override)
    if sys.platform == "win32":
        return Path(os.environ["APPDATA"]) / "onebell" / "credentials.json"
    base = os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config"
    return Path(base) / "onebell" / "credentials.json"


class CredentialStore:
    def __init__(self, path: Path | str | None = None) -> None:
        self.path = Path(path) if path else default_path()
        self._lock = Lock()

    def accounts(self) -> dict[str, Account]:
        try:
            data = json.loads(self.path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            return {}
        except ValueError as error:
            raise OneBellError(f"{self.path} is not valid JSON") from error
        accounts = data.get("accounts") if isinstance(data, dict) else None
        if not isinstance(accounts, dict):
            raise OneBellError(f"{self.path} is not an onebell credentials file")
        return accounts

    def save(self, name: str, account: Account) -> None:
        with self._lock:
            accounts = self.accounts()
            accounts[name] = account
            self._write(accounts)

    def remove(self, name: str) -> bool:
        with self._lock:
            accounts = self.accounts()
            if accounts.pop(name, None) is None:
                return False
            self._write(accounts)
            return True

    def _write(self, accounts: dict[str, Account]) -> None:
        self.path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
        # mkstemp creates the file readable by this user only. The rename keeps it whole.
        handle, temporary = tempfile.mkstemp(dir=self.path.parent, prefix=".credentials-")
        try:
            with os.fdopen(handle, "w", encoding="utf-8") as file:
                json.dump({"version": 1, "accounts": accounts}, file, indent=2)
            os.replace(temporary, self.path)
        except BaseException:
            Path(temporary).unlink(missing_ok=True)
            raise


class OAuthToken:
    """Returns a valid access token, and refreshes and saves it when it is about to expire."""

    def __init__(
        self,
        store: CredentialStore,
        name: str,
        *,
        transport: Transport | None = None,
        clock: Callable[[], float] = time.time,
    ) -> None:
        self._store = store
        self._name = name
        self._transport = transport or urllib_transport
        self._clock = clock
        self._lock = Lock()

    def __call__(self) -> str:
        with self._lock:
            account = self._store.accounts().get(self._name)
            if account is None:
                raise OneBellError(f"not signed in to {self._name}")
            if account["expires_at"] - EXPIRY_MARGIN_SECONDS <= self._clock():
                account = self._refresh(account)
            return str(account["access_token"])

    def _refresh(self, account: Account) -> Account:
        form = {
            "client_id": account["client_id"],
            "grant_type": "refresh_token",
            "refresh_token": account["refresh_token"],
        }
        if account.get("client_secret"):
            form["client_secret"] = account["client_secret"]
        try:
            reply = post_form(account["token_url"], form, self._transport)
        except OneBellError as error:
            if error.status in (400, 401):
                raise OneBellError(
                    f"the {self._name} sign-in has expired, run: onebell login {self._name}",
                    status=error.status,
                ) from error
            raise
        updated = {**account, **token_fields(reply, self._clock())}
        self._store.save(self._name, updated)
        return updated


def send_form(url: str, form: dict[str, str], transport: Transport) -> Response:
    headers = {
        "Content-Type": "application/x-www-form-urlencoded",
        "Accept": "application/json",
        "User-Agent": USER_AGENT,
    }
    return transport("POST", url, headers, urllib.parse.urlencode(form).encode())


def post_form(url: str, form: dict[str, str], transport: Transport) -> dict[str, Any]:
    return read_json(send_form(url, form, transport))


def token_fields(reply: dict[str, Any], now: float) -> Account:
    fields: Account = {
        "access_token": reply["access_token"],
        "expires_at": int(now) + int(reply.get("expires_in", 3600)),
    }
    # Microsoft sends a new refresh token each time. Google usually sends none.
    if reply.get("refresh_token"):
        fields["refresh_token"] = reply["refresh_token"]
    return fields


def login_microsoft(
    client_id: str,
    services: Sequence[str],
    *,
    tenant: str = "common",
    show: Callable[[str], None] = print,
    transport: Transport = urllib_transport,
    sleep: Callable[[float], None] = time.sleep,
    clock: Callable[[], float] = time.time,
) -> Account:
    """Sign in with a code typed at microsoft.com. Works over SSH and needs no local server."""
    unknown = set(services) - set(MICROSOFT_SCOPES)
    if unknown or not services:
        raise ValueError(f"choose from {', '.join(MICROSOFT_SCOPES)}")
    scopes = ["offline_access", "User.Read"]
    for service in services:
        scopes += MICROSOFT_SCOPES[service]
    base = f"{MICROSOFT_LOGIN}/{urllib.parse.quote(tenant, safe='')}/oauth2/v2.0"
    started = post_form(
        f"{base}/devicecode", {"client_id": client_id, "scope": " ".join(scopes)}, transport
    )
    show(f"Open {started['verification_uri']} and enter the code {started['user_code']}")
    interval = float(started.get("interval", 5))
    deadline = clock() + float(started["expires_in"])
    form = {
        "client_id": client_id,
        "grant_type": "urn:ietf:params:oauth:grant-type:device_code",
        "device_code": started["device_code"],
    }
    while clock() < deadline:
        sleep(interval)
        reply = send_form(f"{base}/token", form, transport)
        if reply.status == 400:
            problem = json.loads(reply.body).get("error")
            if problem == "authorization_pending":
                continue
            if problem == "slow_down":
                interval += 5
                continue
        return {
            "client_id": client_id,
            "token_url": f"{base}/token",
            "services": list(services),
            **token_fields(read_json(reply), clock()),
        }
    raise OneBellError("the sign-in code expired before it was used")


def login_google(
    client_id: str,
    client_secret: str,
    *,
    open_url: Callable[[str], object],
    transport: Transport = urllib_transport,
    timeout: float = LOGIN_TIMEOUT_SECONDS,
) -> Account:
    """Sign in through the browser, with the reply sent to a one-time port on this computer."""
    state = secrets.token_urlsafe(24)
    verifier = secrets.token_urlsafe(64)
    digest = hashlib.sha256(verifier.encode()).digest()
    answer: dict[str, str] = {}

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self) -> None:
            query = dict(urllib.parse.parse_qsl(urllib.parse.urlsplit(self.path).query))
            valid = secrets.compare_digest(query.get("state", "").encode(), state.encode())
            if valid:
                answer.update(query)
            self.send_response(200 if valid else 400)
            self.send_header("Content-Type", "text/plain; charset=utf-8")
            self.end_headers()
            text = "You can close this tab and go back to onebell." if valid else "Not expected."
            self.wfile.write(text.encode())

        def log_message(self, format: str, *args: Any) -> None:
            """Keep the sign-in code out of the terminal."""

    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        redirect = f"http://127.0.0.1:{server.server_port}"
        open_url(
            GOOGLE_AUTH_URL
            + "?"
            + urllib.parse.urlencode(
                {
                    "client_id": client_id,
                    "redirect_uri": redirect,
                    "response_type": "code",
                    "scope": GMAIL_SCOPE,
                    "code_challenge": base64.urlsafe_b64encode(digest).rstrip(b"=").decode(),
                    "code_challenge_method": "S256",
                    "state": state,
                    "access_type": "offline",
                    "prompt": "consent",
                }
            )
        )
        deadline = time.monotonic() + timeout
        while not answer and time.monotonic() < deadline:
            server.timeout = max(0.1, deadline - time.monotonic())
            server.handle_request()
    if not answer:
        raise OneBellError("no reply from the browser sign-in")
    if "code" not in answer:
        raise OneBellError(f"Google sign-in failed: {answer.get('error', 'no code returned')}")
    form = {
        "client_id": client_id,
        "code": answer["code"],
        "code_verifier": verifier,
        "grant_type": "authorization_code",
        "redirect_uri": redirect,
    }
    if client_secret:
        form["client_secret"] = client_secret
    reply = post_form(GOOGLE_TOKEN_URL, form, transport)
    return {
        "client_id": client_id,
        "client_secret": client_secret,
        "token_url": GOOGLE_TOKEN_URL,
        **token_fields(reply, time.time()),
    }


def sources_from_store(
    store: CredentialStore | None = None, *, transport: Transport | None = None
) -> list[Source]:
    """Build a source for every account that is signed in."""
    store = store or CredentialStore()
    accounts = store.accounts()
    sources: list[Source] = []
    if "slack" in accounts:
        slack = accounts["slack"]
        sources.append(
            SlackSource(
                slack["access_token"], channels=slack.get("channels", []), transport=transport
            )
        )
    if "google" in accounts:
        google = OAuthToken(store, "google", transport=transport)
        sources.append(GmailSource(google, transport=transport))
    if "microsoft" in accounts:
        account = accounts["microsoft"]
        token = OAuthToken(store, "microsoft", transport=transport)
        services = account["services"]
        if "outlook" in services:
            sources.append(OutlookSource(token, transport=transport))
        if "teams" in services:
            sources.append(TeamsSource(token, transport=transport))
        if "sharepoint" in services:
            sources.append(
                SharePointSource(token, sites=account.get("sites", []), transport=transport)
            )
    return sources
