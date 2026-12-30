# onebell

One list for your Slack, Gmail, Outlook, Teams and SharePoint notifications. It comes as a Python
package and a .NET package that work the same way, plus an `onebell` command for the terminal.

```text
* Dec 30 09:12  slack       Message from Priya: Can you review the plan?
* Dec 30 09:05  teams       Launch planning: Moved the call to 3pm
* Dec 30 08:50  gmail       Your ticket has shipped: It should arrive on Friday
  Dec 30 08:28  sharepoint  Budget 2027.xlsx: Sam changed this file
* Dec 30 07:41  outlook     Notes from Monday: Here is what we agreed
```

- It only reads. It cannot send, delete or mark anything as read.
- It runs on your computer and talks directly to each service. There is no onebell server.
- If one service fails, you still get the others, and you are told what went wrong.
- The Python and .NET libraries use no other packages.

> Version 0.1 is tested with made-up replies based on each service's documentation, not yet with live
> accounts.

## Try it without an account

```bash
pip install onebell                      # Python 3.10 or later
dotnet tool install --global OneBell.Tool   # or .NET 8 or later

onebell demo
```

## Connect your accounts

Each service needs a one-time setup, because you create your own app registration with it. Connect
only the ones you use.

| Service | Guide | What you may need |
|---|---|---|
| Slack | [docs/slack.md](https://github.com/MohitNagpaldce/onebell/blob/main/docs/slack.md) | Approval, if your workspace restricts apps |
| Gmail | [docs/gmail.md](https://github.com/MohitNagpaldce/onebell/blob/main/docs/gmail.md) | A Google Cloud project |
| Outlook, Teams, SharePoint | [docs/microsoft.md](https://github.com/MohitNagpaldce/onebell/blob/main/docs/microsoft.md) | Approval, if your company restricts app sign-ins |

Then:

```bash
onebell list                 # unread from the last 24 hours
onebell list --since 7d --all --json
onebell watch                # keeps running, checks every two minutes
```

## Use it from Python

```python
from onebell import Inbox, sources_from_store

result = Inbox(sources_from_store()).fetch()
for item in result.notifications:
    print(item.timestamp, item.source, item.title, item.url)
print(result.errors)   # for example {"slack": "HTTP 401 (sign in again)"}
```

Already have an access token? Pass it, or a function that returns one:

```python
from onebell import GmailSource, Inbox, SlackSource

inbox = Inbox([SlackSource("xoxp-..."), GmailSource(get_google_token)])
```

## Use it from C#

```csharp
using OneBell;

var inbox = new Inbox(new CredentialStore().Sources());
var result = await inbox.FetchAsync(new FetchOptions { Limit = 50 });
foreach (var item in result.Notifications)
    Console.WriteLine($"{item.Timestamp} {item.Source} {item.Title} {item.Url}");
```

Install the library with `dotnet add package OneBell`.

## What each service shows

| Service | Included | Not included |
|---|---|---|
| Slack | Direct and group messages; mentions of you in channels you list | Other channel messages, thread replies |
| Gmail | Inbox mail | Other labels |
| Outlook | Inbox mail | Other folders, calendar reminders |
| Teams | The latest message in each chat | Channel posts, which need an administrator's approval |
| SharePoint | Files other people changed that you can open | Microsoft offers no list of SharePoint notifications |

Slack checks up to 30 direct conversations each time and tells you if there were more.

## Add another service

Write a class with a `name` and a `fetch` method (`INotificationSource` in C#) and pass it to
`Inbox`. See [CONTRIBUTING.md](https://github.com/MohitNagpaldce/onebell/blob/main/CONTRIBUTING.md).

## Where your sign-ins are kept

In one file that only your user account can read: `~/.config/onebell/credentials.json`, or
`%APPDATA%\onebell\credentials.json` on Windows. The tokens in it are not encrypted, so treat it
like a password. `onebell logout slack` removes an account from this file. To cancel access fully,
also remove the app in that service's settings.

## Licence

MIT. onebell is an independent project and is not connected to Slack, Google or Microsoft.
