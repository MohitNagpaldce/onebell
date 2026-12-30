"""One list for your Slack, Gmail, Outlook, Teams and SharePoint notifications."""

from .auth import CredentialStore, OAuthToken, sources_from_store
from .http import OneBellError
from .inbox import Inbox
from .models import FetchOptions, InboxResult, Kind, Notification, SourceResult
from .sources import (
    GmailSource,
    OutlookSource,
    SharePointSource,
    SlackSource,
    Source,
    TeamsSource,
)

__version__ = "0.1.0"

__all__ = [
    "CredentialStore",
    "FetchOptions",
    "GmailSource",
    "Inbox",
    "InboxResult",
    "Kind",
    "Notification",
    "OAuthToken",
    "OneBellError",
    "OutlookSource",
    "SharePointSource",
    "SlackSource",
    "Source",
    "SourceResult",
    "TeamsSource",
    "sources_from_store",
]
