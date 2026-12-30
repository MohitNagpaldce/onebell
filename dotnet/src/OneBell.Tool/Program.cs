using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using OneBell;

return await Cli.RunAsync(args, Console.Out, Console.Error);

public static class Cli
{
    private const string Help = """
        One list for your Slack, Gmail, Outlook, Teams and SharePoint notifications.

        onebell demo                        show made-up notifications, no accounts needed
        onebell list [options] [--json]     show notifications once
        onebell watch [options] [--interval 120]
                                            keep running and print new notifications
        onebell status                      show which accounts are signed in
        onebell login slack [--channel ID]...
        onebell login google --client-id ID
        onebell login microsoft --client-id ID [--tenant ID]
                                [--services outlook,teams,sharepoint] [--site URL]...
        onebell logout slack|google|microsoft

        Options for list and watch:
          --since 24h    how far back, like 30m, 24h or 7d
          --limit 25     most items per service (1 to 100)
          --all          include items you have already read
        """;

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter errors)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            var words = new Arguments(args);
            return (words.Command, words.Target) switch
            {
                ("" or "help" or "--help" or "-h", _) => Print(output, Help),
                ("--version", _) => Print(output, "onebell " + typeof(Inbox).Assembly.GetName().Version!.ToString(3)),
                ("demo", _) => Demo(output),
                ("list", _) => await ListAsync(words, output, errors, stop.Token),
                ("watch", _) => await WatchAsync(words, output, errors, stop.Token),
                ("status", _) => Status(output),
                ("login", "slack") => await LoginSlackAsync(words, output, stop.Token),
                ("login", "google") => await LoginGoogleAsync(words, output, stop.Token),
                ("login", "microsoft") => await LoginMicrosoftAsync(words, output, stop.Token),
                ("logout", "slack" or "google" or "microsoft") => Logout(words.Target, output),
                _ => throw new ArgumentException("unknown command, try: onebell --help"),
            };
        }
        catch (Exception error) when (error is OneBellException or ArgumentException)
        {
            errors.WriteLine($"onebell: {error.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    private static int Print(TextWriter output, string text)
    {
        output.WriteLine(text);
        return 0;
    }

    private static Inbox ConnectedInbox()
    {
        var sources = new CredentialStore().Sources();
        return sources.Count > 0
            ? new Inbox(sources)
            : throw new OneBellException("no accounts yet. Try: onebell demo, then: onebell --help");
    }

    private static async Task<int> ListAsync(Arguments words, TextWriter output, TextWriter errors, CancellationToken ct)
    {
        words.Allow("--since", "--limit", "--all", "--json");
        var result = await ConnectedInbox().FetchAsync(words.FetchOptions(), ct);
        if (words.Has("--json"))
        {
            output.WriteLine(result.ToJson());
        }
        else
        {
            PrintItems(result.Notifications, output);
            if (result.Notifications.Count == 0 && result.Errors.Count == 0) output.WriteLine("Nothing new.");
            PrintProblems(result, errors);
        }
        return result.Errors.Count > 0 ? 1 : 0;
    }

    private static async Task<int> WatchAsync(Arguments words, TextWriter output, TextWriter errors, CancellationToken ct)
    {
        words.Allow("--since", "--limit", "--all", "--interval");
        var interval = words.Number("--interval", 120);
        if (interval < 60) throw new ArgumentException("--interval must be at least 60 seconds");
        var inbox = ConnectedInbox();
        // The time is part of the key, so a file that changes again is shown again.
        var seen = new HashSet<(string, DateTimeOffset)>();
        while (true)
        {
            var result = await inbox.FetchAsync(words.FetchOptions(), ct);
            PrintItems(result.Notifications.Where(n => seen.Add((n.Id, n.Timestamp))), output);
            PrintProblems(result, errors);
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
        }
    }

    private static int Demo(TextWriter output)
    {
        var now = DateTimeOffset.UtcNow;
        Notification Row(int minutes, string source, NotificationKind kind, string title, string preview, bool? unread = true) =>
            new($"demo:{minutes}", source, kind, title, preview, "Demo", now.AddMinutes(-minutes), null, unread);
        output.WriteLine("Made-up data:");
        PrintItems(
        [
            Row(4, "slack", NotificationKind.DirectMessage, "Message from Priya", "Can you review the plan?"),
            Row(11, "teams", NotificationKind.Chat, "Launch planning", "Moved the call to 3pm"),
            Row(26, "gmail", NotificationKind.Mail, "Your ticket has shipped", "It should arrive on Friday"),
            Row(48, "sharepoint", NotificationKind.File, "Budget 2027.xlsx", "Sam changed this file", null),
            Row(95, "outlook", NotificationKind.Mail, "Notes from Monday", "Here is what we agreed"),
        ], output);
        return 0;
    }

    private static int Status(TextWriter output)
    {
        var accounts = new CredentialStore().Accounts();
        if (accounts.Count == 0) output.WriteLine("No accounts are signed in.");
        foreach (var (name, account) in accounts)
        {
            var services = (account?["services"] as JsonArray)?.Select(s => (string)s!);
            output.WriteLine(services is null ? name : $"{name}: {string.Join(", ", services)}");
        }
        return 0;
    }

    private static async Task<int> LoginSlackAsync(Arguments words, TextWriter output, CancellationToken ct)
    {
        words.Allow("--channel");
        var token = ReadSecret("Slack user token (starts with xoxp-): ");
        if (!token.StartsWith("xoxp-", StringComparison.Ordinal))
            throw new ArgumentException("that is not a Slack user token, it should start with xoxp-");
        await new SlackSource(token).CheckAsync(ct);
        new CredentialStore().Save("slack", new JsonObject { ["access_token"] = token, ["channels"] = ToArray(words.All("--channel")) });
        return Print(output, "Slack is connected.");
    }

    private static async Task<int> LoginGoogleAsync(Arguments words, TextWriter output, CancellationToken ct)
    {
        words.Allow("--client-id");
        var clientId = words.Required("--client-id");
        var secret = ReadSecret("Google client secret: ");
        var account = await SignIn.GoogleAsync(clientId, secret, url =>
        {
            output.WriteLine($"Opening your browser. If it does not open, visit:\n{url}");
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // No browser here. The address is printed above.
            }
        }, cancellationToken: ct);
        new CredentialStore().Save("google", account);
        return Print(output, "Gmail is connected.");
    }

    private static async Task<int> LoginMicrosoftAsync(Arguments words, TextWriter output, CancellationToken ct)
    {
        words.Allow("--client-id", "--tenant", "--services", "--site");
        var services = (words.One("--services") ?? "outlook,teams,sharepoint")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var account = await SignIn.MicrosoftAsync(
            words.Required("--client-id"), services, output.WriteLine, words.One("--tenant") ?? "common", cancellationToken: ct);
        account["sites"] = ToArray(words.All("--site"));
        new CredentialStore().Save("microsoft", account);
        return Print(output, $"Connected: {string.Join(", ", services)}.");
    }

    private static int Logout(string name, TextWriter output) =>
        Print(output, new CredentialStore().Remove(name) ? $"Forgot {name}." : $"{name} was not signed in.");

    private static void PrintItems(IEnumerable<Notification> items, TextWriter output)
    {
        foreach (var item in items)
        {
            var mark = item.IsUnread == true ? "*" : " ";
            var when = item.Timestamp.ToLocalTime().ToString("MMM dd HH:mm", CultureInfo.InvariantCulture);
            var text = item.Preview.Length > 0 ? $"{item.Title}: {item.Preview}" : item.Title;
            output.WriteLine($"{mark} {when}  {item.Source,-10}  {text}");
            if (item.Url is not null) output.WriteLine(new string(' ', 28) + item.Url);
        }
    }

    private static void PrintProblems(InboxResult result, TextWriter errors)
    {
        foreach (var (name, message) in result.Errors) errors.WriteLine($"onebell: {name} failed: {message}");
        foreach (var (name, messages) in result.Warnings)
            foreach (var message in messages) errors.WriteLine($"onebell: {name}: {message}");
    }

    private static JsonArray ToArray(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());

    private static string ReadSecret(string prompt)
    {
        Console.Error.Write(prompt);
        if (Console.IsInputRedirected) return (Console.In.ReadLine() ?? "").Trim();
        var typed = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var key && key.Key != ConsoleKey.Enter)
        {
            if (key.Key != ConsoleKey.Backspace) typed.Append(key.KeyChar);
            else if (typed.Length > 0) typed.Length--;
        }
        Console.Error.WriteLine();
        return typed.ToString().Trim();
    }
}

/// <summary>A small command-line reader, so the tool needs no other packages.</summary>
internal sealed class Arguments
{
    private static readonly string[] Switches = ["--all", "--json"];
    private readonly List<(string Name, string Value)> _options = [];

    public Arguments(string[] args)
    {
        Command = args.FirstOrDefault() ?? "";
        var rest = args.Skip(1).ToArray();
        for (var i = 0; i < rest.Length; i++)
        {
            if (!rest[i].StartsWith("--", StringComparison.Ordinal))
            {
                if (Target.Length > 0 || Command is not ("login" or "logout"))
                    throw new ArgumentException($"unexpected word: {rest[i]}");
                Target = rest[i];
            }
            else if (Switches.Contains(rest[i])) _options.Add((rest[i], ""));
            else if (i + 1 < rest.Length) _options.Add((rest[i], rest[++i]));
            else throw new ArgumentException($"{rest[i]} needs a value");
        }
    }

    public string Command { get; }

    public string Target { get; } = "";

    public void Allow(params string[] names)
    {
        foreach (var (name, _) in _options)
            if (!names.Contains(name)) throw new ArgumentException($"unknown option: {name}");
    }

    public bool Has(string name) => _options.Any(o => o.Name == name);

    public IEnumerable<string> All(string name) => _options.Where(o => o.Name == name).Select(o => o.Value);

    public string? One(string name) => All(name).LastOrDefault();

    public string Required(string name) => One(name) ?? throw new ArgumentException($"{name} is required");

    public int Number(string name, int fallback) => One(name) is not { } text ? fallback
        : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number
        : throw new ArgumentException($"{name} needs a whole number");

    public FetchOptions FetchOptions()
    {
        var age = One("--since") ?? "24h";
        if (age.Length < 2 || !int.TryParse(age[..^1], NumberStyles.None, CultureInfo.InvariantCulture, out var amount))
            amount = -1;
        var span = (age[^1..], amount) switch
        {
            (_, < 0 or > 100_000) => throw new ArgumentException("--since takes a number and m, h or d, like 24h"),
            ("m", _) => TimeSpan.FromMinutes(amount),
            ("h", _) => TimeSpan.FromHours(amount),
            ("d", _) => TimeSpan.FromDays(amount),
            _ => throw new ArgumentException("--since takes a number and m, h or d, like 24h"),
        };
        var limit = Number("--limit", 25);
        if (limit is < 1 or > OneBell.FetchOptions.MaxLimit)
            throw new ArgumentException($"--limit must be between 1 and {OneBell.FetchOptions.MaxLimit}");
        return new FetchOptions { Since = DateTimeOffset.UtcNow - span, Limit = limit, UnreadOnly = !Has("--all") };
    }
}
