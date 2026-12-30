from __future__ import annotations

from ..http import ApiClient, TokenProvider, Transport
from ..models import (
    FetchOptions,
    Kind,
    Notification,
    SourceResult,
    clean_text,
    format_time,
    parse_time,
)
from .base import GRAPH


class OutlookSource:
    """Mail in the Outlook inbox. Needs the delegated ``Mail.Read`` permission."""

    name = "outlook"

    def __init__(self, token: str | TokenProvider, *, transport: Transport | None = None) -> None:
        self._api = ApiClient(token, transport)

    def fetch(self, options: FetchOptions) -> SourceResult:
        # Graph needs the sorted property to come first in the filter.
        condition = f"receivedDateTime ge {format_time(options.since)}"
        if options.unread_only:
            condition += " and isRead eq false"
        page = self._api.get(
            f"{GRAPH}/me/mailFolders/inbox/messages",
            {
                "$select": "id,subject,bodyPreview,from,receivedDateTime,isRead,webLink",
                "$filter": condition,
                "$orderby": "receivedDateTime desc",
                "$top": options.limit,
            },
        )
        items = []
        for message in page.get("value", []):
            sender = (message.get("from") or {}).get("emailAddress") or {}
            items.append(
                Notification(
                    id=f"outlook:{message['id']}",
                    source=self.name,
                    kind=Kind.MAIL,
                    title=clean_text(message.get("subject")) or "(no subject)",
                    preview=clean_text(message.get("bodyPreview")),
                    sender=clean_text(sender.get("name") or sender.get("address")),
                    timestamp=parse_time(message["receivedDateTime"]),
                    url=message.get("webLink"),
                    is_unread=not message.get("isRead", False),
                )
            )
        return SourceResult(items)
