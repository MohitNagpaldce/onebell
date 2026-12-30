from __future__ import annotations

import argparse
import getpass
import json
import re
import sys
import time
import webbrowser
from collections.abc import Sequence
from datetime import datetime, timedelta, timezone

from . import __version__
from .auth import (
    MICROSOFT_SCOPES,
    CredentialStore,
    login_google,
    login_microsoft,
    sources_from_store,
)
from .demo import demo_result
from .http import OneBellError
from .inbox import Inbox
from .models import FetchOptions, InboxResult, Notification
from .sources import SlackSource

_AGE = re.compile(r"^(\d+)([mhd])$")
_UNITS = {"m": "minutes", "h": "hours", "d": "days"}


def main(argv: Sequence[str] | None = None) -> int:
    args = _parser().parse_args(argv)
    try:
        return int(args.run(args))
    except (OneBellError, ValueError) as error:
        print(f"onebell: {error}", file=sys.stderr)
        return 1
    except KeyboardInterrupt:
        return 130


def _parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="onebell",
        description="One list for your Slack, Gmail, Outlook, Teams and SharePoint notifications.",
    )
    parser.add_argument("--version", action="version", version=f"onebell {__version__}")
    commands = parser.add_subparsers(required=True, metavar="command")

    show = commands.add_parser("list", help="show notifications once")
    _list_options(show)
    show.add_argument("--json", action="store_true", help="print JSON")
    show.set_defaults(run=_list)

    watch = commands.add_parser("watch", help="keep running and print new notifications")
    _list_options(watch)
    watch.add_argument(
        "--interval", type=int, default=120, help="seconds between checks (default 120, minimum 60)"
    )
    watch.set_defaults(run=_watch)

    demo = commands.add_parser("demo", help="show made-up notifications, no accounts needed")
    demo.set_defaults(run=_demo)

    status = commands.add_parser("status", help="show which accounts are signed in")
    status.set_defaults(run=_status)

    login = commands.add_parser("login", help="connect an account")
    services = login.add_subparsers(required=True, metavar="service")
    slack = services.add_parser("slack", help="paste a Slack user token")
    slack.add_argument(
        "--channel", action="append", default=[], help="channel ID to check for mentions of you"
    )
    slack.set_defaults(run=_login_slack)
    google = services.add_parser("google", help="connect Gmail")
    google.add_argument("--client-id", required=True)
    google.set_defaults(run=_login_google)
    microsoft = services.add_parser("microsoft", help="connect Outlook, Teams and SharePoint")
    microsoft.add_argument("--client-id", required=True)
    microsoft.add_argument("--tenant", default="common", help="directory ID (default: common)")
    microsoft.add_argument(
        "--services",
        default="outlook,teams,sharepoint",
        help="comma-separated list (default: outlook,teams,sharepoint)",
    )
    microsoft.add_argument(
        "--site", action="append", default=[], help="SharePoint site URL to limit results to"
    )
    microsoft.set_defaults(run=_login_microsoft)

    logout = commands.add_parser("logout", help="forget an account on this computer")
    logout.add_argument("account", choices=["slack", "google", "microsoft"])
    logout.set_defaults(run=_logout)
    return parser


def _list_options(parser: argparse.ArgumentParser) -> None:
    parser.add_argument("--since", type=_age, default="24h", help="how far back, like 30m, 24h, 7d")
    parser.add_argument("--limit", type=int, default=25, help="most items per service (1 to 100)")
    parser.add_argument("--all", action="store_true", help="include items you have already read")


def _age(text: str) -> timedelta:
    match = _AGE.match(text)
    if not match:
        raise argparse.ArgumentTypeError("use a number and m, h or d, like 24h")
    return timedelta(**{_UNITS[match.group(2)]: int(match.group(1))})


def _fetch(args: argparse.Namespace, inbox: Inbox) -> InboxResult:
    since = datetime.now(timezone.utc) - args.since
    return inbox.fetch(FetchOptions(since=since, limit=args.limit, unread_only=not args.all))


def _connected_inbox() -> Inbox:
    sources = sources_from_store()
    if not sources:
        raise OneBellError("no accounts yet. Try: onebell demo, then: onebell login --help")
    return Inbox(sources)


def _list(args: argparse.Namespace) -> int:
    result = _fetch(args, _connected_inbox())
    if args.json:
        print(json.dumps(result.to_dict(), indent=2, ensure_ascii=False))
    else:
        _print_items(result.notifications)
        if not result.notifications and not result.errors:
            print("Nothing new.")
        _print_problems(result)
    return 1 if result.errors else 0


def _watch(args: argparse.Namespace) -> int:
    if args.interval < 60:
        raise ValueError("--interval must be at least 60 seconds")
    inbox = _connected_inbox()
    seen: set[tuple[str, datetime]] = set()
    while True:
        result = _fetch(args, inbox)
        # The time is part of the key, so a file that changes again is shown again.
        fresh = [n for n in result.notifications if (n.id, n.timestamp) not in seen]
        _print_items(fresh)
        _print_problems(result)
        seen.update((n.id, n.timestamp) for n in fresh)
        time.sleep(args.interval)


def _demo(args: argparse.Namespace) -> int:
    print("Made-up data:")
    _print_items(demo_result().notifications)
    return 0


def _status(args: argparse.Namespace) -> int:
    accounts = CredentialStore().accounts()
    if not accounts:
        print("No accounts are signed in.")
    for name, account in accounts.items():
        services = account.get("services")
        print(f"{name}: {', '.join(services)}" if services else name)
    return 0


def _login_slack(args: argparse.Namespace) -> int:
    token = getpass.getpass("Slack user token (starts with xoxp-): ").strip()
    if not token.startswith("xoxp-"):
        raise ValueError("that is not a Slack user token, it should start with xoxp-")
    SlackSource(token).check()
    CredentialStore().save("slack", {"access_token": token, "channels": args.channel})
    print("Slack is connected.")
    return 0


def _login_google(args: argparse.Namespace) -> int:
    secret = getpass.getpass("Google client secret: ").strip()

    def open_url(url: str) -> None:
        print(f"Opening your browser. If it does not open, visit:\n{url}")
        webbrowser.open(url)

    CredentialStore().save("google", login_google(args.client_id, secret, open_url=open_url))
    print("Gmail is connected.")
    return 0


def _login_microsoft(args: argparse.Namespace) -> int:
    services = [name.strip() for name in args.services.split(",") if name.strip()]
    if not set(services) <= set(MICROSOFT_SCOPES):
        raise ValueError(f"--services takes {', '.join(MICROSOFT_SCOPES)}")
    account = login_microsoft(args.client_id, services, tenant=args.tenant)
    CredentialStore().save("microsoft", {**account, "sites": args.site})
    print(f"Connected: {', '.join(services)}.")
    return 0


def _logout(args: argparse.Namespace) -> int:
    removed = CredentialStore().remove(args.account)
    print(f"Forgot {args.account}." if removed else f"{args.account} was not signed in.")
    return 0


def _print_items(items: Sequence[Notification]) -> None:
    for item in items:
        mark = "*" if item.is_unread else " "
        when = item.timestamp.astimezone().strftime("%b %d %H:%M")
        text = f"{item.title}: {item.preview}" if item.preview else item.title
        print(f"{mark} {when}  {item.source:<10}  {text}")
        if item.url:
            print(f"{'':28}{item.url}")


def _print_problems(result: InboxResult) -> None:
    for name, message in result.errors.items():
        print(f"onebell: {name} failed: {message}", file=sys.stderr)
    for name, messages in result.warnings.items():
        for message in messages:
            print(f"onebell: {name}: {message}", file=sys.stderr)
