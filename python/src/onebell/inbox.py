from __future__ import annotations

from collections.abc import Iterable
from concurrent.futures import ThreadPoolExecutor

from .http import OneBellError
from .models import FetchOptions, InboxResult, SourceResult
from .sources import Source


class Inbox:
    """Reads several sources at once and merges them, newest first."""

    def __init__(self, sources: Iterable[Source]) -> None:
        self._sources = list(sources)
        names = [source.name for source in self._sources]
        if len(set(names)) != len(names):
            raise ValueError("each source needs a different name")

    def fetch(self, options: FetchOptions | None = None) -> InboxResult:
        """Fetch from every source. One failing source is reported and does not hide the rest."""
        chosen = options or FetchOptions()
        if not self._sources:
            return InboxResult([], {}, {})
        with ThreadPoolExecutor(max_workers=len(self._sources)) as pool:
            outcomes = list(pool.map(lambda source: _try(source, chosen), self._sources))
        merged = {}
        errors: dict[str, str] = {}
        warnings: dict[str, list[str]] = {}
        for source, outcome in zip(self._sources, outcomes, strict=True):
            if isinstance(outcome, str):
                errors[source.name] = outcome
                continue
            merged.update({item.id: item for item in outcome.notifications})
            if outcome.warnings:
                warnings[source.name] = outcome.warnings
        items = sorted(merged.values(), key=lambda item: item.id)
        items.sort(key=lambda item: item.timestamp, reverse=True)
        return InboxResult(items, errors, warnings)


def _try(source: Source, options: FetchOptions) -> SourceResult | str:
    try:
        return source.fetch(options)
    except OneBellError as error:
        return str(error)
    except Exception as error:  # A changed reply format must not take down the other sources.
        return f"unexpected reply from {source.name}: {type(error).__name__}: {error}"
