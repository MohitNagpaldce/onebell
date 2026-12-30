from __future__ import annotations

import re
from collections.abc import Sequence
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta, timezone
from threading import Lock
from typing import Any

from ..http import ApiClient, OneBellError, TokenProvider, Transport
from ..models import FetchOptions, Kind, Notification, SourceResult, clean_text

BASE = "https://slack.com/api"
MAX_PAGES = 10
_EPOCH = datetime(1970, 1, 1, tzinfo=timezone.utc)
_USER = re.compile(r"<@([UW][A-Z0-9]+)(?:\|[^>]*)?>")
_LINK = re.compile(r"<(?:[^<>|]*\|)?([^<>|]*)>")
# Joins, topic changes and similar. Messages from apps and with files are kept.
_KEEP_SUBTYPES = {None, "bot_message", "file_share", "me_message", "thread_broadcast"}


class SlackSource:
    """Slack direct messages, plus mentions of you in the channels you list.

    Needs a user token (``xoxp-``) with ``im:read``, ``im:history``, ``mpim:read``,
    ``mpim:history`` and ``users:read``. Channels also need ``channels:read`` and
    ``channels:history`` (``groups:read`` and ``groups:history`` for private ones).
    """

    name = "slack"

    def __init__(
        self,
        token: str | TokenProvider,
        *,
        channels: Sequence[str] = (),
        max_conversations: int = 30,
        transport: Transport | None = None,
    ) -> None:
        self._channels = tuple(channels)
        self._max_conversations = max_conversations
        self._api = ApiClient(token, transport)
        self._names: dict[str, str] = {}
        self._names_lock = Lock()

    def check(self) -> None:
        """Raise :class:`~onebell.OneBellError` if Slack does not accept the token."""
        self._call("auth.test", {})

    def fetch(self, options: FetchOptions) -> SourceResult:
        me = self._call("auth.test", {})
        direct, more = self._direct_conversations()
        warnings = []
        if more:
            warnings.append(
                f"only the first {self._max_conversations} direct conversations were checked; "
                "raise max_conversations to check more"
            )
        jobs = [(channel, False) for channel in direct]
        jobs += [(channel, True) for channel in self._channels]
        with ThreadPoolExecutor(max_workers=4) as pool:
            batches = pool.map(lambda job: self._read(job[0], job[1], me, options), jobs)
            items = [item for batch in batches for item in batch]
        items.sort(key=lambda item: item.timestamp, reverse=True)
        return SourceResult(items[: options.limit], warnings)

    def _direct_conversations(self) -> tuple[list[str], bool]:
        found: list[str] = []
        cursor = ""
        for _ in range(MAX_PAGES):
            params = {"types": "im,mpim", "exclude_archived": "true", "limit": 200}
            if cursor:
                params["cursor"] = cursor
            page = self._call("users.conversations", params)
            found += [c["id"] for c in page["channels"] if not c.get("is_user_deleted")]
            cursor = (page.get("response_metadata") or {}).get("next_cursor", "")
            if not cursor or len(found) > self._max_conversations:
                break
        more = len(found) > self._max_conversations or bool(cursor)
        return found[: self._max_conversations], more

    def _read(
        self, channel: str, mentions_only: bool, me: dict[str, Any], options: FetchOptions
    ) -> list[Notification]:
        history = self._call(
            "conversations.history",
            {"channel": channel, "oldest": f"{options.since.timestamp():.6f}", "limit": 100},
        )
        mine = me["user_id"]
        messages = [
            m
            for m in history["messages"]
            if m.get("user") != mine
            and m.get("subtype") in _KEEP_SUBTYPES
            and (not mentions_only or f"<@{mine}" in m.get("text", ""))
        ]
        if not messages:
            return []
        info = self._call("conversations.info", {"channel": channel})["channel"]
        last_read = info.get("last_read")
        items = []
        for message in messages:
            sent = _ts(message["ts"])
            unread = None if last_read is None else sent > _ts(last_read)
            if options.unread_only and unread is False:
                continue
            sender = self._sender(message)
            if mentions_only:
                title = f"{sender} mentioned you in #{info.get('name', channel)}"
            elif info.get("is_mpim"):
                title = f"Group message from {sender}"
            else:
                title = f"Message from {sender}"
            items.append(
                Notification(
                    id=f"slack:{channel}:{message['ts']}",
                    source=self.name,
                    kind=Kind.MENTION if mentions_only else Kind.DIRECT_MESSAGE,
                    title=clean_text(title),
                    preview=clean_text(self._plain(message.get("text", ""))),
                    sender=sender,
                    timestamp=sent,
                    url=f"{me['url']}archives/{channel}/p{message['ts'].replace('.', '')}",
                    is_unread=unread,
                )
            )
        return items

    def _sender(self, message: dict[str, Any]) -> str:
        if message.get("user"):
            return self._user_name(message["user"])
        return clean_text(message.get("username")) or "An app"

    def _user_name(self, user: str) -> str:
        with self._names_lock:
            if user not in self._names:
                try:
                    data = self._call("users.info", {"user": user})["user"]
                    profile = data.get("profile") or {}
                    name = profile.get("display_name") or data.get("real_name") or data.get("name")
                    self._names[user] = clean_text(name) or user
                except OneBellError:
                    # A name is a nicety. Show the id rather than lose the message.
                    self._names[user] = user
            return self._names[user]

    def _plain(self, text: str) -> str:
        text = _USER.sub(lambda match: "@" + self._user_name(match.group(1)), text)
        return _LINK.sub(lambda match: match.group(1), text)

    def _call(self, method: str, params: dict[str, Any]) -> dict[str, Any]:
        # Slack reports most failures as HTTP 200 with ok set to false.
        data = self._api.get(f"{BASE}/{method}", params)
        if not data.get("ok"):
            error = data.get("error", "unknown_error")
            needed = f" (needs {data['needed']})" if data.get("needed") else ""
            raise OneBellError(f"Slack {method} failed: {error}{needed}")
        return data


def _ts(value: str) -> datetime:
    seconds, _, fraction = value.partition(".")
    micros = int(fraction[:6].ljust(6, "0") or 0)
    return _EPOCH + timedelta(seconds=int(seconds), microseconds=micros)
