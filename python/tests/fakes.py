from __future__ import annotations

import json
from collections.abc import Mapping
from pathlib import Path
from typing import Any
from urllib.parse import parse_qsl, urlsplit

from onebell.http import Response

TESTDATA = Path(__file__).parents[2] / "testdata"


def load(name: str) -> dict[str, Any]:
    return json.loads((TESTDATA / f"{name}.json").read_text(encoding="utf-8"))


class FakeTransport:
    """Answers from a list of routes. A request that matches no route fails the test."""

    def __init__(self, routes: list[dict[str, Any]], token: str = "secret-token") -> None:
        self.routes = routes
        self.token = token
        self.calls: list[str] = []

    def __call__(
        self, method: str, url: str, headers: Mapping[str, str], body: bytes | None
    ) -> Response:
        assert headers["Authorization"] == f"Bearer {self.token}"
        self.calls.append(url)
        parts = urlsplit(url)
        address = f"{parts.scheme}://{parts.netloc}{parts.path}"
        query = dict(parse_qsl(parts.query))
        text = json.loads(body) if body else {}
        for route in self.routes:
            if (
                route["method"] == method
                and route["url"] == address
                and route["query"].items() <= query.items()
                and route.get("body_contains", "") in json.dumps(text)
            ):
                return reply(route["json"], route.get("status", 200))
        raise AssertionError(f"unexpected request: {method} {url} {text}")


def reply(data: Any, status: int = 200, **headers: str) -> Response:
    return Response(status, headers, json.dumps(data).encode())
