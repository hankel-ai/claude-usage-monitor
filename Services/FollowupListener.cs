using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeUsageMonitor.Services;

/// <summary>
/// The Windows side of Claude Followup: waits for answers tapped on the phone and hands each one to the
/// followup skill's script, which checks it and starts the work.
///
/// Nothing is remembered here. Every start reads all answers ntfy still has, so one given while this PC
/// was off is not lost, and the script ignores those it already handled.
/// </summary>
public sealed class FollowupListener
{
    private readonly string _configPath;
    private readonly string _scriptPath;
    private readonly Action<string> _log;
    private CancellationTokenSource? _stop;

    public FollowupListener(string configPath, string scriptPath, Action<string> log)
    {
        _configPath = configPath;
        _scriptPath = scriptPath;
        _log = log;
    }

    /// <summary>ntfy sends a sign of life every 45 seconds. Two missed ones mean a dead connection.</summary>
    public TimeSpan Silence { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Above the longest the script may take: 150 s for another command, 90 s for herdr, network.</summary>
    public TimeSpan ScriptLimit { get; init; } = TimeSpan.FromMinutes(5);

    public Func<int, TimeSpan> RetryDelay { get; init; } = FollowupProtocol.RetryDelay;

    /// <summary>Raised on a background thread, only when it changes.</summary>
    public event Action<bool>? ConnectionChanged;

    /// <summary>True when the followup skill is installed and configured on this PC.</summary>
    public bool IsSetUp => File.Exists(_scriptPath) && ReadConfig() != null;

    public void Start()
    {
        Stop();
        _stop = new CancellationTokenSource();
        var token = _stop.Token;
        _ = Task.Run(() => ListenAsync(token));
    }

    /// <summary>Ends the connection. A script that is running finishes its work.</summary>
    public void Stop()
    {
        _stop?.Cancel();
        _stop = null;
    }

    private FollowupConfig? ReadConfig()
    {
        try { return FollowupProtocol.TryParseConfig(File.ReadAllText(_configPath), out var config) ? config : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task ListenAsync(CancellationToken stop)
    {
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        var since = "all";
        var failures = 0;
        bool? connected = null;

        void Report(bool now, string line)
        {
            if (connected == now) return;
            connected = now;
            _log(line);
            ConnectionChanged?.Invoke(now);
        }

        while (true)
        {
            var problem = "connection closed";
            try
            {
                // Read again for every connection: a new token needs no restart.
                var config = ReadConfig() ?? throw new InvalidDataException("not set up, config.json is missing or incomplete");
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(stop);
                silence.CancelAfter(Silence);
                using var request = new HttpRequestMessage(HttpMethod.Get, FollowupProtocol.StreamUrl(config, since));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, silence.Token);
                response.EnsureSuccessStatusCode();
                failures = 0;
                Report(true, "OK    Followup: waiting for answers");

                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(silence.Token), new UTF8Encoding(false));
                while (await reader.ReadLineAsync(silence.Token) is { } line)
                {
                    silence.CancelAfter(Timeout.InfiniteTimeSpan);   // the script may take longer than that
                    if (FollowupProtocol.TryParseLine(line, out var id, out var message))
                    {
                        await RunScriptAsync(message);
                        since = id;
                    }
                    silence.CancelAfter(Silence);
                }
            }
            catch (Exception ex)
            {
                problem = ex is OperationCanceledException ? "no sign of life" : ex.Message;
            }

            if (stop.IsCancellationRequested) return;
            // ntfy now and then refuses a valid token, so a refusal is treated like any other failure.
            failures++;
            Report(false, $"WARN  Followup: offline, trying again ({problem})");
            try { await Task.Delay(RetryDelay(failures), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Runs "followup.ps1 answer" with the message on standard input. Never throws.</summary>
    private async Task RunScriptAsync(string message)
    {
        try
        {
            var info = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", _scriptPath, "answer" })
                info.ArgumentList.Add(argument);
            info.Environment.Remove("PSModulePath");   // PowerShell 7's value breaks Windows PowerShell

            using var process = Process.Start(info)!;
            // Read, but do not wait for the end of it: a herdr that the script starts keeps both open.
            _ = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.BaseStream.WriteAsync(new UTF8Encoding(false).GetBytes(message));
            process.StandardInput.Close();

            using var limit = new CancellationTokenSource(ScriptLimit);
            try { await process.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                _log($"ERROR Followup: script did not end within {ScriptLimit.TotalSeconds:0} s, stopped it");
                return;
            }
            if (process.ExitCode == 0) return;
            await Task.WhenAny(errors, Task.Delay(1000));
            _log($"ERROR Followup: script ended with {process.ExitCode}. {(errors.IsCompletedSuccessfully ? errors.Result.Trim() : "")}");
        }
        catch (Exception ex)
        {
            _log($"ERROR Followup: script could not run: {ex.Message}");
        }
    }
}
