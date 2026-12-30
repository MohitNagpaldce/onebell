"""The shapes every source is converted into."""

from __future__ import annotations

import html
import re
from dataclasses import dataclass, field
from datetime import datetime, timedelta, timezone
from enum import Enum
from typing import Any

PREVIEW_LENGTH = 200
MAX_LIMIT = 100


class Kind(str, Enum):
    MAIL = "mail"
    DIRECT_MESSAGE = "direct_message"
    MENTION = "mention"
    CHAT = "chat"
    FILE = "file"


@dataclass(frozen=True)
class Notification:
    """One item from any service.

    ``is_unread`` is ``None`` when the service does not say.
    """

    id: str
    source: str
    kind: Kind
    title: str
    preview: str
    sender: str
    timestamp: datetime
    url: str | None = None
    is_unread: bool | None = None

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "source": self.source,
            "kind": self.kind.value,
            "title": self.title,
            "preview": self.preview,
            "sender": self.sender,
            "timestamp": format_time(self.timestamp),
            "url": self.url,
            "is_unread": self.is_unread,
        }


@dataclass(frozen=True)
class FetchOptions:
    """What to ask each source for. ``limit`` applies to each source separately."""

    since: datetime = field(
        default_factory=lambda: datetime.now(timezone.utc) - timedelta(hours=24)
    )
    limit: int = 25
    unread_only: bool = True

    def __post_init__(self) -> None:
        if self.since.tzinfo is None:
            raise ValueError("since must include a time zone")
        if not 1 <= self.limit <= MAX_LIMIT:
            raise ValueError(f"limit must be between 1 and {MAX_LIMIT}")


@dataclass(frozen=True)
class SourceResult:
    notifications: list[Notification]
    warnings: list[str] = field(default_factory=list)


@dataclass(frozen=True)
class InboxResult:
    """Everything that was fetched, plus what went wrong, keyed by source name."""

    notifications: list[Notification]
    errors: dict[str, str]
    warnings: dict[str, list[str]]

    def to_dict(self) -> dict[str, Any]:
        return {
            "notifications": [n.to_dict() for n in self.notifications],
            "errors": self.errors,
            "warnings": self.warnings,
        }


_TAG = re.compile(r"<[^>]*>")
_SPACE = re.compile(r"\s+")
# Control characters could otherwise drive the reader's terminal.
_CONTROL = re.compile(r"[\x00-\x08\x0e-\x1f\x7f-\x9f]")


def clean_text(value: str | None, *, is_html: bool = False, limit: int = PREVIEW_LENGTH) -> str:
    text = value or ""
    if is_html:
        text = _TAG.sub(" ", text)
    text = html.unescape(text)
    text = _SPACE.sub(" ", _CONTROL.sub("", text)).strip()
    return text if len(text) <= limit else text[: limit - 1].rstrip() + "…"


_TIME = re.compile(r"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d+))?(Z|[+-]\d\d:\d\d)$")


def parse_time(value: str) -> datetime:
    """Parse an ISO 8601 time. Microsoft Graph can send seven fractional digits."""
    match = _TIME.match(value)
    if not match:
        raise ValueError(f"not a timestamp: {value!r}")
    base, fraction, zone = match.groups()
    micros = (fraction or "0")[:6].ljust(6, "0")
    offset = "+00:00" if zone == "Z" else zone
    return datetime.fromisoformat(f"{base}.{micros}{offset}").astimezone(timezone.utc)


def format_time(value: datetime) -> str:
    return value.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
