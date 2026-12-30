import pytest

from fakes import FakeTransport, load, reply
from onebell import (
    FetchOptions,
    GmailSource,
    Inbox,
    OneBellError,
    OutlookSource,
    SharePointSource,
    SlackSource,
    TeamsSource,
)
from onebell.http import ApiClient, Response, urllib_transport
from onebell.models import clean_text, parse_time

TOKEN = "secret-token"
SOURCES = {
    "gmail": GmailSource,
    "outlook": OutlookSource,
    "teams": TeamsSource,
    "sharepoint": SharePointSource,
    "slack": SlackSource,
}


def options(**changes):
    values = {"since": parse_time("2026-12-29T12:00:00Z"), "limit": 25, "unread_only": True}
    return FetchOptions(**{**values, **changes})


@pytest.mark.parametrize("name", SOURCES)
def test_shared_fixture(name):
    case = load(name)
    extra = {"channels": case["slack_channels"]} if name == "slack" else {}
    source = SOURCES[name](TOKEN, transport=FakeTransport(case["routes"]), **extra)
    chosen = {**case["options"], "since": parse_time(case["options"]["since"])}
    assert Inbox([source]).fetch(FetchOptions(**chosen)).to_dict() == case["expected"]


def test_one_failing_source_does_not_hide_the_others():
    def refuse(*_):
        return reply({"error": {"message": "Token expired"}}, 401)

    good = OutlookSource(TOKEN, transport=FakeTransport(load("outlook")["routes"]))
    result = Inbox([TeamsSource(TOKEN, transport=refuse), good]).fetch(options())
    assert result.errors == {"teams": "HTTP 401 (sign in again): Token expired"}
    assert [n.source for n in result.notifications] == ["outlook", "outlook"]


def test_changed_reply_format_is_reported_as_an_error():
    source = TeamsSource(TOKEN, transport=lambda *_: reply({"unexpected": 1}))
    assert (
        "unexpected reply from teams: KeyError" in Inbox([source]).fetch(options()).errors["teams"]
    )


def test_teams_read_messages_are_included_on_request():
    source = TeamsSource(TOKEN, transport=FakeTransport(load("teams")["routes"]))
    items = source.fetch(options(unread_only=False)).notifications
    assert [(n.preview, n.is_unread) for n in items][1] == ("read already", False)


def test_teams_limit_stops_early():
    transport = FakeTransport(load("teams")["routes"])
    assert len(TeamsSource(TOKEN, transport=transport).fetch(options(limit=1)).notifications) == 1
    assert len(transport.calls) == 2


def test_graph_link_to_another_host_is_not_followed():
    routes = load("teams")["routes"]
    routes[1]["json"]["@odata.nextLink"] = "https://graph.microsoft.com.evil.example/x"
    with pytest.raises(OneBellError, match="another host"):
        TeamsSource(TOKEN, transport=FakeTransport(routes)).fetch(options())


def test_sharepoint_sites_limit_the_search():
    routes = load("sharepoint")["routes"]
    routes[1]["body_contains"] = 'AND (path:\\"https://a.example/x\\" OR path:\\"https://b\\")'
    sites = ["https://a.example/x", "https://b"]
    source = SharePointSource(TOKEN, sites=sites, transport=FakeTransport(routes))
    assert len(source.fetch(options()).notifications) == 1
    with pytest.raises(ValueError):
        SharePointSource(TOKEN, sites=['x" OR path:"y'])


def test_slack_says_when_conversations_were_skipped():
    source = SlackSource(
        TOKEN, max_conversations=1, transport=FakeTransport(load("slack")["routes"])
    )
    assert "only the first 1 direct" in source.fetch(options()).warnings[0]


def test_slack_error_inside_http_200():
    def refuse(*_):
        return reply({"ok": False, "error": "missing_scope", "needed": "im:read"})

    with pytest.raises(OneBellError, match=r"auth.test failed: missing_scope \(needs im:read\)"):
        SlackSource(TOKEN, transport=refuse).fetch(options())


def test_rate_limit_waits_once_then_continues():
    answers = [reply({}, 429, **{"retry-after": "3"}), reply({"ok": 1})]
    waits = []
    api = ApiClient(TOKEN, lambda *_: answers.pop(0), waits.append)
    assert api.get("https://example.com") == {"ok": 1}
    assert waits == [3.0]


def test_long_rate_limit_is_an_error_not_a_long_wait():
    api = ApiClient(TOKEN, lambda *_: reply({}, 429, **{"retry-after": "600"}))
    with pytest.raises(OneBellError, match="600 seconds"):
        api.get("https://example.com")


def test_non_json_reply():
    api = ApiClient(TOKEN, lambda *_: Response(200, {}, b"<html>"))
    with pytest.raises(OneBellError, match="not JSON"):
        api.get("https://example.com")


def test_redirects_are_not_followed():
    import threading
    from http.server import BaseHTTPRequestHandler, HTTPServer

    hits = []

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            hits.append(self.path)
            self.send_response(302)
            self.send_header("Location", "/stolen")
            self.end_headers()

        def log_message(self, *_):
            pass

    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        threading.Thread(target=server.serve_forever, daemon=True).start()
        answer = urllib_transport("GET", f"http://127.0.0.1:{server.server_port}/a", {}, None)
        server.shutdown()
    assert (answer.status, hits) == (302, ["/a"])


def test_options_and_text_rules():
    with pytest.raises(ValueError):
        options(limit=0)
    with pytest.raises(ValueError):
        options(since=parse_time("2026-12-29T12:00:00Z").replace(tzinfo=None))
    assert clean_text("a\x1b]0;x\x07\n b") == "a]0;x b"
    with pytest.raises(ValueError):
        Inbox([GmailSource(TOKEN), GmailSource(TOKEN)])
