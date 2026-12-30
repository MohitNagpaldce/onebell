import json
import os
import stat
import urllib.request
from urllib.parse import parse_qs, urlsplit

import pytest

from fakes import reply
from onebell import CredentialStore, OAuthToken, OneBellError, sources_from_store
from onebell.auth import login_google, login_microsoft
from onebell.cli import main


@pytest.fixture
def store(tmp_path, monkeypatch):
    path = tmp_path / "config" / "credentials.json"
    monkeypatch.setenv("ONEBELL_CREDENTIALS", str(path))
    return CredentialStore()


def account(**changes):
    return {
        "client_id": "app",
        "token_url": "https://login.example/token",
        "access_token": "old",
        "refresh_token": "r1",
        "expires_at": 1000,
        "services": ["outlook", "teams", "sharepoint"],
        **changes,
    }


def test_store_round_trip_and_permissions(store):
    assert store.accounts() == {}
    store.save("slack", {"access_token": "x"})
    assert store.accounts() == {"slack": {"access_token": "x"}}
    if os.name == "posix":
        assert stat.S_IMODE(store.path.stat().st_mode) == 0o600
    assert store.remove("slack") and not store.remove("slack")


def test_damaged_store_is_reported(store):
    store.path.parent.mkdir()
    store.path.write_text("{")
    with pytest.raises(OneBellError, match="not valid JSON"):
        store.accounts()


def test_token_is_reused_until_it_is_about_to_expire(store):
    store.save("microsoft", account())
    sent = []

    def transport(method, url, headers, body):
        sent.append(parse_qs(body.decode()))
        return reply({"access_token": "new", "refresh_token": "r2", "expires_in": 3600})

    now = [800.0]
    token = OAuthToken(store, "microsoft", transport=transport, clock=lambda: now[0])
    assert token() == "old" and sent == []
    now[0] = 900.0
    assert token() == "new" and token() == "new"
    assert len(sent) == 1 and sent[0]["refresh_token"] == ["r1"]
    saved = store.accounts()["microsoft"]
    assert (saved["refresh_token"], saved["expires_at"]) == ("r2", 4500)
    assert saved["services"] == ["outlook", "teams", "sharepoint"]


def test_revoked_sign_in_says_what_to_run(store):
    store.save("google", account())
    token = OAuthToken(store, "google", transport=lambda *_: reply({"error": "invalid_grant"}, 400))
    with pytest.raises(OneBellError, match="run: onebell login google"):
        token()


def test_microsoft_device_login():
    answers = [
        reply(
            {
                "device_code": "d",
                "user_code": "ABC",
                "verification_uri": "https://microsoft.com/devicelogin",
                "expires_in": 900,
                "interval": 5,
            }
        ),
        reply({"error": "authorization_pending"}, 400),
        reply({"error": "slow_down"}, 400),
        reply({"access_token": "a", "refresh_token": "r", "expires_in": 60}),
    ]
    urls, waits, shown = [], [], []

    def transport(method, url, headers, body):
        urls.append((url, parse_qs(body.decode())))
        return answers.pop(0)

    got = login_microsoft(
        "app",
        ["teams"],
        tenant="contoso.com",
        show=shown.append,
        transport=transport,
        sleep=waits.append,
        clock=lambda: 0.0,
    )
    assert urls[0][1]["scope"] == ["offline_access User.Read Chat.Read"]
    assert urls[0][0] == "https://login.microsoftonline.com/contoso.com/oauth2/v2.0/devicecode"
    assert waits == [5.0, 5.0, 10.0] and "ABC" in shown[0]
    assert got["refresh_token"] == "r" and got["services"] == ["teams"]


def test_microsoft_login_refused():
    answers = [
        reply({"device_code": "d", "user_code": "A", "verification_uri": "u", "expires_in": 9}),
        reply({"error": "authorization_declined"}, 400),
    ]
    with pytest.raises(OneBellError, match="authorization_declined"):
        login_microsoft(
            "app",
            ["teams"],
            show=lambda _: None,
            transport=lambda *_: answers.pop(0),
            sleep=lambda _: None,
        )


def test_google_login_ignores_a_reply_with_the_wrong_state():
    import threading

    sent = {}

    def browser(url):
        query = parse_qs(urlsplit(url).query)
        back = query["redirect_uri"][0]

        def visit():
            for state in ("wrong", query["state"][0]):
                try:
                    urllib.request.urlopen(f"{back}/?state={state}&code=code-{state[:5]}")
                except urllib.error.HTTPError as error:
                    assert error.code == 400

        threading.Thread(target=visit).start()
        sent["state"] = query["state"][0]

    def transport(method, url, headers, body):
        sent["form"] = parse_qs(body.decode())
        return reply({"access_token": "a", "refresh_token": "r", "expires_in": 60})

    got = login_google("app", "s", open_url=browser, transport=transport, timeout=10)
    assert sent["form"]["code"] == [f"code-{sent['state'][:5]}"]
    assert len(sent["form"]["code_verifier"][0]) >= 43
    assert got["access_token"] == "a"


def test_sources_follow_the_signed_in_accounts(store):
    store.save("slack", {"access_token": "x"})
    store.save("google", account())
    store.save("microsoft", account(services=["outlook", "sharepoint"]))
    names = [source.name for source in sources_from_store(store)]
    assert names == ["slack", "gmail", "outlook", "sharepoint"]


def test_cli_demo_status_logout(store, capsys):
    assert main(["demo"]) == 0
    assert "Budget 2027.xlsx" in capsys.readouterr().out
    assert main(["list"]) == 1
    assert "no accounts yet" in capsys.readouterr().err
    store.save("microsoft", account(services=["teams"]))
    assert main(["status"]) == 0
    assert capsys.readouterr().out == "microsoft: teams\n"
    assert main(["logout", "microsoft"]) == 0
    assert store.accounts() == {}
    assert main(["watch", "--interval", "5"]) == 1


def test_cli_json(store, monkeypatch, capsys):
    from onebell import demo

    store.save("slack", {"access_token": "x"})
    monkeypatch.setattr("onebell.cli.Inbox.fetch", lambda self, options: demo.demo_result())
    assert main(["list", "--json", "--since", "7d", "--all"]) == 0
    assert len(json.loads(capsys.readouterr().out)["notifications"]) == 5


def test_cli_rejects_a_bot_token(store, monkeypatch, capsys):
    monkeypatch.setattr("getpass.getpass", lambda _: "xoxb-1")
    assert main(["login", "slack"]) == 1
    assert "xoxp-" in capsys.readouterr().err
