from __future__ import annotations

from typing import Any

from ..http import ApiClient, TokenProvider, Transport
from ..models import FetchOptions, Kind, Notification, SourceResult, clean_text, parse_time
from .base import GRAPH, graph_pages

MAX_PAGES = 4


class TeamsSource:
    """The latest message in each Teams chat.

    Needs the delegated ``Chat.Read`` and ``User.Read`` permissions. Channel messages are not
    included, because reading them needs an administrator's approval.
    """

    name = "teams"

    def __init__(self, token: str | TokenProvider, *, transport: Transport | None = None) -> None:
        self._api = ApiClient(token, transport)

    def fetch(self, options: FetchOptions) -> SourceResult:
        my_id = self._api.get(f"{GRAPH}/me", {"$select": "id"})["id"]
        params = {
            "$expand": "lastMessagePreview",
            "$orderby": "lastMessagePreview/createdDateTime desc",
            "$top": 50,
        }
        items: list[Notification] = []
        for page in graph_pages(self._api, f"{GRAPH}/me/chats", params, MAX_PAGES):
            for chat in page.get("value", []):
                message = chat.get("lastMessagePreview")
                if not message:
                    continue
                if parse_time(message["createdDateTime"]) < options.since:
                    return SourceResult(items)
                item = self._convert(chat, message, my_id)
                if item and (item.is_unread or not options.unread_only):
                    items.append(item)
                    if len(items) == options.limit:
                        return SourceResult(items)
        return SourceResult(items)

    def _convert(
        self, chat: dict[str, Any], message: dict[str, Any], my_id: str
    ) -> Notification | None:
        if message.get("isDeleted") or message.get("messageType", "message") != "message":
            return None
        people = message.get("from") or {}
        author = people.get("user") or people.get("application") or {}
        if author.get("id") == my_id:
            return None
        sent = parse_time(message["createdDateTime"])
        read_until = (chat.get("viewpoint") or {}).get("lastMessageReadDateTime")
        body = message.get("body") or {}
        sender = clean_text(author.get("displayName")) or "Unknown sender"
        return Notification(
            id=f"teams:{chat['id']}:{message['id']}",
            source=self.name,
            kind=Kind.CHAT,
            title=clean_text(chat.get("topic")) or f"Chat with {sender}",
            preview=clean_text(body.get("content"), is_html=body.get("contentType") == "html"),
            sender=sender,
            timestamp=sent,
            url=chat.get("webUrl"),
            is_unread=read_until is None or sent > parse_time(read_until),
        )
