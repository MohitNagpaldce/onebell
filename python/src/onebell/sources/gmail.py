from __future__ import annotations

import math
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from email.utils import parseaddr
from typing import Any

from ..http import ApiClient, TokenProvider, Transport
from ..models import FetchOptions, Kind, Notification, SourceResult, clean_text

BASE = "https://gmail.googleapis.com/gmail/v1/users/me/messages"


class GmailSource:
    """Mail in the Gmail inbox. Needs the ``gmail.readonly`` scope."""

    name = "gmail"

    def __init__(self, token: str | TokenProvider, *, transport: Transport | None = None) -> None:
        self._api = ApiClient(token, transport)

    def fetch(self, options: FetchOptions) -> SourceResult:
        query = f"in:inbox after:{math.floor(options.since.timestamp())}"
        if options.unread_only:
            query += " is:unread"
        listing = self._api.get(BASE, {"q": query, "maxResults": options.limit})
        ids = [item["id"] for item in listing.get("messages", [])]
        with ThreadPoolExecutor(max_workers=5) as pool:
            return SourceResult(list(pool.map(self._read, ids)))

    def _read(self, message_id: str) -> Notification:
        message = self._api.get(
            f"{BASE}/{message_id}",
            {"format": "metadata", "metadataHeaders": ["From", "Subject"]},
        )
        headers = _headers(message)
        name, address = parseaddr(headers.get("from", ""))
        return Notification(
            id=f"gmail:{message_id}",
            source=self.name,
            kind=Kind.MAIL,
            title=clean_text(headers.get("subject")) or "(no subject)",
            preview=clean_text(message.get("snippet")),
            sender=clean_text(name or address),
            timestamp=datetime.fromtimestamp(int(message["internalDate"]) / 1000, timezone.utc),
            url=f"https://mail.google.com/mail/#all/{message['threadId']}",
            is_unread="UNREAD" in message.get("labelIds", []),
        )


def _headers(message: dict[str, Any]) -> dict[str, str]:
    found = message.get("payload", {}).get("headers", [])
    return {header["name"].lower(): header["value"] for header in found}
