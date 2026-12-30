from __future__ import annotations

from collections.abc import Sequence
from datetime import timezone
from typing import Any

from ..http import ApiClient, TokenProvider, Transport
from ..models import FetchOptions, Kind, Notification, SourceResult, clean_text, parse_time
from .base import GRAPH

PAGE_SIZE = 100


class SharePointSource:
    """Files that other people changed recently, in SharePoint and OneDrive.

    Needs the delegated ``Files.Read.All`` and ``User.Read`` permissions. Microsoft Graph has no
    list of SharePoint notifications and no read state, so ``is_unread`` is always ``None``.
    Pass ``sites`` (site URLs) to limit results to the sites you care about.
    """

    name = "sharepoint"

    def __init__(
        self,
        token: str | TokenProvider,
        *,
        sites: Sequence[str] = (),
        transport: Transport | None = None,
    ) -> None:
        if any('"' in site for site in sites):
            raise ValueError("a site URL cannot contain a double quote")
        self._sites = tuple(sites)
        self._api = ApiClient(token, transport)

    def fetch(self, options: FetchOptions) -> SourceResult:
        me = self._api.get(f"{GRAPH}/me", {"$select": "displayName,mail,userPrincipalName"})
        since = options.since.astimezone(timezone.utc)
        query = f"isDocument:true AND LastModifiedTime>={since:%Y-%m-%d}"
        if self._sites:
            query += " AND (" + " OR ".join(f'path:"{site}"' for site in self._sites) + ")"
        reply = self._api.post(
            f"{GRAPH}/search/query",
            {
                "requests": [
                    {
                        "entityTypes": ["driveItem"],
                        "query": {"queryString": query},
                        "from": 0,
                        "size": PAGE_SIZE,
                        "sortProperties": [{"name": "lastModifiedDateTime", "isDescending": True}],
                    }
                ]
            },
        )
        items: list[Notification] = []
        for answer in reply.get("value", []):
            for container in answer.get("hitsContainers", []):
                for hit in container.get("hits", []):
                    item = self._convert(hit["resource"], me)
                    if item and item.timestamp >= options.since:
                        items.append(item)
        items.sort(key=lambda item: item.timestamp, reverse=True)
        return SourceResult(items[: options.limit])

    def _convert(self, file: dict[str, Any], me: dict[str, Any]) -> Notification | None:
        editor = (file.get("lastModifiedBy") or {}).get("user") or {}
        if _is_me(editor, me):
            return None
        name = clean_text(file.get("name")) or "(unnamed file)"
        sender = clean_text(editor.get("displayName")) or "Someone"
        drive = (file.get("parentReference") or {}).get("driveId", "")
        return Notification(
            id=f"sharepoint:{drive}:{file.get('id') or file.get('webUrl')}",
            source=self.name,
            kind=Kind.FILE,
            title=name,
            preview=f"{sender} changed this file",
            sender=sender,
            timestamp=parse_time(file["lastModifiedDateTime"]),
            url=file.get("webUrl"),
            is_unread=None,
        )


def _is_me(editor: dict[str, Any], me: dict[str, Any]) -> bool:
    email = (editor.get("email") or "").lower()
    if email:
        return email in {(me.get(key) or "").lower() for key in ("mail", "userPrincipalName")}
    name = editor.get("displayName")
    return bool(name) and name == me.get("displayName")
