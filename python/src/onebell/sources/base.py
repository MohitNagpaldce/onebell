from __future__ import annotations

from collections.abc import Iterator
from typing import Any, Protocol
from urllib.parse import urlsplit

from ..http import ApiClient, OneBellError
from ..models import FetchOptions, SourceResult

GRAPH = "https://graph.microsoft.com/v1.0"


class Source(Protocol):
    """Implement this to add a service of your own to an :class:`~onebell.Inbox`."""

    @property
    def name(self) -> str: ...

    def fetch(self, options: FetchOptions) -> SourceResult: ...


def graph_pages(
    api: ApiClient, url: str, params: dict[str, Any], max_pages: int
) -> Iterator[dict[str, Any]]:
    page = api.get(url, params)
    for _ in range(max_pages - 1):
        yield page
        link = page.get("@odata.nextLink")
        if not link:
            return
        # The token goes with the request, so only follow links back to the same host.
        target = urlsplit(link)
        if (target.scheme, target.netloc) != ("https", urlsplit(GRAPH).netloc):
            raise OneBellError("Microsoft Graph returned a link to another host")
        page = api.get(link)
    yield page
