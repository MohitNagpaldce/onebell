"""Made-up notifications, so people can try the command before connecting anything."""

from __future__ import annotations

from datetime import datetime, timedelta, timezone

from .models import InboxResult, Kind, Notification


def demo_result() -> InboxResult:
    now = datetime.now(timezone.utc)
    rows = [
        (4, "slack", Kind.DIRECT_MESSAGE, "Message from Priya", "Can you review the plan?", True),
        (11, "teams", Kind.CHAT, "Launch planning", "Moved the call to 3pm", True),
        (26, "gmail", Kind.MAIL, "Your ticket has shipped", "It should arrive on Friday", True),
        (48, "sharepoint", Kind.FILE, "Budget 2027.xlsx", "Sam changed this file", None),
        (95, "outlook", Kind.MAIL, "Notes from Monday", "Here is what we agreed", True),
    ]
    items = [
        Notification(
            id=f"demo:{index}",
            source=source,
            kind=kind,
            title=title,
            preview=preview,
            sender="Demo",
            timestamp=now - timedelta(minutes=minutes),
            is_unread=unread,
        )
        for index, (minutes, source, kind, title, preview, unread) in enumerate(rows)
    ]
    return InboxResult(items, {}, {})
