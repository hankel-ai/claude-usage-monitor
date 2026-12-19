using System.Diagnostics;
using System.Text;
using ClaudeUsageMonitor.Services;
using ClaudeUsageMonitor.Tests;

// Try-out against a real ntfy and the real script (see try-page.mjs of the reply page): runs the listener
// until standard input closes.   FollowupTests.exe listen <config.json> <script.ps1>
if (args.Length == 3 && args[0] == "listen")
{
    var live = new FollowupListener(args[1], args[2], Console.WriteLine);
    live.Start();
    Console.In.ReadToEnd();
    live.Stop();
    return 0;
}

// Minimal dependency-free test runner for the Claude Followup listener. Returns a non-zero exit
// code on any failure. Run: dotnet run --project tests/FollowupTests
int failures = 0;
void Check(bool cond, string msg)
{
    if (cond) { Console.WriteLine($"ok  {msg}"); }
    else { Console.WriteLine($"FAIL {msg}"); failures++; }
}

// --- Protocol -----------------------------------------------------------------------
Check(!FollowupProtocol.TryParseLine(FakeNtfy.Open, out _, out _), "open line is no message");
Check(!FollowupProtocol.TryParseLine(FakeNtfy.Keepalive, out _, out _), "keepalive line is no message");
Check(FollowupProtocol.TryParseLine(FakeNtfy.Message("abc123", "{\"v\":1}"), out var lineId, out var lineText) &&
      lineId == "abc123" && lineText == "{\"v\":1}", "message line gives id and text");
foreach (var bad in new[] { "", "not json", "[]", "\"text\"", "{}", "{\"event\":\"message\"}", "{\"event\":\"message\",\"id\":5,\"message\":\"x\"}" })
    Check(!FollowupProtocol.TryParseLine(bad, out _, out _), $"'{bad}' is no message");

const string goodConfig = """{"ntfyUrl":"https://ntfy.example.com/","token":"tk_x","replyTopic":"reply","statusTopic":"status","maxDays":30}""";
Check(FollowupProtocol.TryParseConfig(goodConfig, out var config) &&
      config == new FollowupConfig("https://ntfy.example.com", "reply", "tk_x"), "config parses, slash at the end removed");
foreach (var key in new[] { "ntfyUrl", "token", "replyTopic" })
{
    Check(!FollowupProtocol.TryParseConfig(goodConfig.Replace($"\"{key}\"", "\"other\""), out _), $"config without {key} rejected");
    Check(!FollowupProtocol.TryParseConfig(System.Text.RegularExpressions.Regex.Replace(goodConfig, $"(\"{key}\":)\"[^\"]*\"", "$1\" \""), out _), $"config with empty {key} rejected");
}
foreach (var bad in new[] { "", "not json", "[]", "{\"ntfyUrl\":1}" })
    Check(!FollowupProtocol.TryParseConfig(bad, out _), $"config '{bad}' rejected");

Check(FollowupProtocol.StreamUrl(config, "all") == "https://ntfy.example.com/reply/json?since=all", "stream address from the start");
Check(FollowupProtocol.StreamUrl(config, "a&b") == "https://ntfy.example.com/reply/json?since=a%26b", "stream address is escaped");
var delays = string.Join(",", Enumerable.Range(1, 7).Select(n => FollowupProtocol.RetryDelay(n).TotalSeconds));
Check(delays == "5,10,20,40,60,60,60", $"retry delays (got {delays})");

// --- Listener -----------------------------------------------------------------------
// Each case has its own folder, fake ntfy and stub script, so all run at the same time. The stub keeps
// what it gets: call-N.bin = standard input, call-N.txt = argument | PowerShell version | module path.
const string Stub = """
    param([string]$Command)
    $memory = New-Object IO.MemoryStream
    [Console]::OpenStandardInput().CopyTo($memory)
    $n = @(Get-ChildItem $PSScriptRoot -Filter 'call-*.bin').Count
    [IO.File]::WriteAllBytes("$PSScriptRoot\call-$n.bin", $memory.ToArray())
    [IO.File]::WriteAllText("$PSScriptRoot\call-$n.txt", "$Command|$($PSVersionTable.PSVersion.Major)|$env:PSModulePath")

    """;
// A running script blocks two pool threads (Windows pipes), and here a dozen run at once. Without more
// threads the timers of the other cases come late. The monitor itself runs one script at a time.
ThreadPool.SetMinThreads(100, 100);
Environment.SetEnvironmentVariable("PSModulePath", @"C:\from-the-parent");
const string Answer = "{\"v\":1,\"task\":\"t\",\"code\":\"c0desecret\",\"answer\":\"yes\",\"note\":\"Prüfe \\\"Backup\\\" <b>50%</b> 🔔\"}";

var cases = new (string Name, Func<Case, Task> Run)[]
{
    ("a message reaches the script once, unchanged", async t =>
    {
        t.Script(Stub);
        t.Ntfy(async c => { await c.StartAsync(FakeNtfy.Keepalive, FakeNtfy.Message("m1", Answer)); await c.HoldAsync(); });
        t.Start();
        await t.Calls(1);
        await Task.Delay(700);
        t.Check(t.CallCount == 1, "called once");
        t.Check(t.Input(0).AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(Answer)), "input is the message, byte for byte, no BOM");
        var about = t.About(0).Split('|');
        t.Check(about[0] == "answer", "command is 'answer'");
        t.Check(about[1] == "5", $"runs in Windows PowerShell 5 (got {about[1]})");
        t.Check(!about[2].Contains("from-the-parent"), "module path of the parent is not passed on");
        t.Check(t.Server.Requests.SequenceEqual(new[] { "/reply/json?since=all | Bearer tk_secret" }), "one request, from the start, with the token");
        t.Check(t.Connection.SequenceEqual(new[] { true }), "reported as connected");
    }),
    ("a dropped connection continues after the last message", async t =>
    {
        t.Script(Stub);
        t.Ntfy(
            c => c.StartAsync(FakeNtfy.Message("m1", "one")),
            async c => { await c.StartAsync(FakeNtfy.Message("m2", "two")); await c.HoldAsync(); });
        t.Start();
        await t.Calls(2);
        t.Check(Encoding.UTF8.GetString(t.Input(0)) == "one" && Encoding.UTF8.GetString(t.Input(1)) == "two", "both handled, in order");
        t.Check(t.Server.Requests.Length == 2 && t.Server.Requests[1].StartsWith("/reply/json?since=m1 "), "second request asks from the last message");
        t.Check(t.Connection.SequenceEqual(new[] { true, false, true }), "reported as connected, offline, connected");
    }),
    ("a script that fails does not stop it", async t =>
    {
        t.Script(Stub + "[Console]::Error.WriteLine('followup: stub failed'); exit 1");
        t.Ntfy(async c => { await c.StartAsync(FakeNtfy.Message("m1", Answer), FakeNtfy.Message("m2", "two")); await c.HoldAsync(); });
        t.Start();
        await t.Calls(2);
        await t.Until(() => t.Log.Count(l => l.Contains("stub failed")) == 2, "reason is in the log");
        t.Check(t.Server.Requests.Length == 1, "connection kept");
    }),
    ("silence means the connection is dead", async t =>
    {
        t.Script(Stub);
        t.Ntfy(async c => { await c.StartAsync(); await c.HoldAsync(); });
        t.Start(silence: 600);
        await t.Until(() => t.Server.Requests.Length >= 2, "connects again");
    }),
    ("signs of life keep the connection", async t =>
    {
        t.Script(Stub);
        t.Ntfy(async c => { await c.StartAsync(); for (var i = 0; i < 10; i++) { await Task.Delay(500); await c.SendAsync(FakeNtfy.Keepalive); } await c.HoldAsync(); });
        t.Start(silence: 3000);
        await Task.Delay(4800);
        t.Check(t.Server.Requests.Length == 1, "one connection");
    }),
    ("a script slower than the silence limit does not cost the connection", async t =>
    {
        t.Script(Stub + "Start-Sleep -Milliseconds 3800");
        t.Ntfy(async c =>
        {
            await c.StartAsync(FakeNtfy.Message("m1", "one"));
            for (var i = 0; i < 20; i++) { await Task.Delay(500); await c.SendAsync(i == 10 ? FakeNtfy.Message("m2", "two") : FakeNtfy.Keepalive); }
            await c.HoldAsync();
        });
        t.Start(silence: 3000);
        await t.Calls(2);
        t.Check(t.Server.Requests.Length == 1, "one connection");
    }),
    ("a refused request is tried again", async t =>
    {
        t.Script(Stub);
        t.Ntfy(
            c => c.RefuseAsync(403),
            async c => { await c.StartAsync(FakeNtfy.Message("m1", "one")); await c.HoldAsync(); });
        t.Start();
        await t.Calls(1);
        t.Check(t.Connection.SequenceEqual(new[] { false, true }), "reported as offline, then connected");
        t.Check(t.Log.Any(l => l.Contains("403")), "status is in the log");
    }),
    ("a program that the script leaves running does not block the next answer", async t =>
    {
        t.Script(Stub + "Start-Process ping.exe -ArgumentList '-n 12 127.0.0.1' -NoNewWindow");
        t.Ntfy(async c => { await c.StartAsync(FakeNtfy.Message("m1", "one"), FakeNtfy.Message("m2", "two")); await c.HoldAsync(); });
        t.Start();
        var clock = Stopwatch.StartNew();
        await t.Calls(2);
        t.Check(clock.Elapsed.TotalSeconds < 9, $"second one handled before the program ended ({clock.Elapsed.TotalSeconds:F1} s)");
    }),
    ("a script that hangs is ended", async t =>
    {
        t.Script(Stub + "if ($memory.Length -eq 4) { Start-Sleep 60 }");   // "hang", but not "two"
        t.Ntfy(async c => { await c.StartAsync(FakeNtfy.Message("m1", "hang"), FakeNtfy.Message("m2", "two")); await c.HoldAsync(); });
        t.Start(scriptLimit: 8000);
        await t.Calls(2);
        t.Check(t.Log.Any(l => l.Contains("did not end")), "that is in the log");
    }),
    ("without a config nothing is asked, and it starts when one appears", async t =>
    {
        t.Script(Stub);
        t.Ntfy(async c => { await c.StartAsync(FakeNtfy.Message("m1", "one")); await c.HoldAsync(); });
        File.Delete(t.ConfigPath);
        t.Check(!t.NewListener().IsSetUp, "not set up without a config");
        t.Start();
        await Task.Delay(500);
        t.Check(t.Server.Requests.Length == 0, "no request");
        t.WriteConfig();
        t.Check(t.NewListener().IsSetUp, "set up with config and script");
        await t.Calls(1);
        File.Delete(t.ScriptPath);
        t.Check(!t.NewListener().IsSetUp, "not set up without the script");
    }),
    ("stop ends it", async t =>
    {
        t.Script(Stub);
        t.Ntfy(async c => { await c.StartAsync(); await c.HoldAsync(); });
        t.Start();
        await t.Until(() => t.Connection.Length == 1, "connected");
        t.Listener!.Stop();
        await t.Until(() => t.Server.OpenConnections == 0, "connection closed");
        await Task.Delay(400);
        t.Check(t.Server.Requests.Length == 1, "no new connection");
        t.Check(t.Connection.SequenceEqual(new[] { true }), "not reported as offline");
    }),
};

var results = await Task.WhenAll(cases.Select(async c =>
{
    using var t = new Case();
    try { await c.Run(t); }
    catch (Exception ex) { t.Check(false, ex.Message); }
    t.Check(!t.Log.Any(l => l.Contains("tk_secret") || l.Contains("c0desecret")), "no token or code in the log");
    return (c.Name, t.Results);
}));
foreach (var (name, checks) in results)
    foreach (var (ok, text) in checks)
        Check(ok, $"{name}: {text}");

Console.WriteLine(failures == 0 ? "All tests passed." : $"{failures} test(s) FAILED.");
return failures == 0 ? 0 : 1;

/// <summary>One listener with its own folder, fake ntfy and record of what happened.</summary>
sealed class Case : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("followup tests ").FullName;   // with a space, on purpose
    private readonly List<string> _log = new();
    private readonly List<bool> _connection = new();

    public FakeNtfy Server = null!;
    public FollowupListener? Listener;
    public List<(bool Ok, string Text)> Results { get; } = new();
    public string ConfigPath => Path.Combine(_folder, "config.json");
    public string ScriptPath => Path.Combine(_folder, "followup.ps1");
    public string[] Log { get { lock (_log) return _log.ToArray(); } }
    public bool[] Connection { get { lock (_connection) return _connection.ToArray(); } }
    public int CallCount => Directory.GetFiles(_folder, "call-*.txt").Length;
    public byte[] Input(int n) => File.ReadAllBytes(Path.Combine(_folder, $"call-{n}.bin"));
    public string About(int n) => File.ReadAllText(Path.Combine(_folder, $"call-{n}.txt"));

    public void Check(bool ok, string text) => Results.Add((ok, text));
    public void Script(string text) => File.WriteAllText(ScriptPath, text);
    public void Ntfy(params Func<FakeNtfy.Connection, Task>[] steps) { Server = new FakeNtfy(steps); WriteConfig(); }
    public void WriteConfig() => File.WriteAllText(ConfigPath,
        $$"""{"ntfyUrl":"{{Server.Url}}/","token":"tk_secret","replyTopic":"reply"}""", new UTF8Encoding(true));

    public FollowupListener NewListener(int silence = 20000, int scriptLimit = 30000)
    {
        var listener = new FollowupListener(ConfigPath, ScriptPath, line => { lock (_log) _log.Add(line); })
        {
            Silence = TimeSpan.FromMilliseconds(silence),
            ScriptLimit = TimeSpan.FromMilliseconds(scriptLimit),
            RetryDelay = _ => TimeSpan.FromMilliseconds(100),
        };
        listener.ConnectionChanged += connected => { lock (_connection) _connection.Add(connected); };
        return listener;
    }

    public void Start(int silence = 20000, int scriptLimit = 30000)
    {
        Listener = NewListener(silence, scriptLimit);
        Listener.Start();
    }

    public Task Calls(int count) => Until(() => CallCount >= count, $"script called {count} time(s)");

    public async Task Until(Func<bool> condition, string text)
    {
        for (var end = DateTime.UtcNow.AddSeconds(40); DateTime.UtcNow < end; await Task.Delay(50))
            if (condition()) { Check(true, text); return; }
        throw new TimeoutException($"timed out: {text}");
    }

    public void Dispose()
    {
        Listener?.Stop();
        Server?.Dispose();
        try { Directory.Delete(_folder, true); } catch { /* a stub still runs */ }
    }
}
