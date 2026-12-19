using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ClaudeUsageMonitor.Tests;

/// <summary>
/// Stands in for ntfy's stream, to drop, refuse or silence a connection at the right moment. Every
/// connection runs the next step it was given; after the last step it stays open without data.
/// </summary>
sealed class FakeNtfy : IDisposable
{
    // Lines as ntfy 2.26.0 sends them.
    public const string Open = """{"id":"ZMLL2xYSvhwG","time":1797708600,"event":"open","topic":"reply"}""";
    public const string Keepalive = """{"id":"3XkQmRnTzZ5p","time":1797708645,"event":"keepalive","topic":"reply"}""";
    public static string Message(string id, string text) =>
        JsonSerializer.Serialize(new { id, time = 1797708605, expires = 1798313405, @event = "message", topic = "reply", message = text });

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Queue<Func<Connection, Task>> _steps;
    private readonly List<string> _requests = new();

    public FakeNtfy(params Func<Connection, Task>[] steps)
    {
        _steps = new Queue<Func<Connection, Task>>(steps);
        _listener.Start();
        _ = AcceptAsync();
    }

    public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    /// <summary>"path | Authorization header" of every request so far.</summary>
    public string[] Requests { get { lock (_requests) return _requests.ToArray(); } }

    public int OpenConnections;

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); } catch { return; }
            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        Interlocked.Increment(ref OpenConnections);
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                var path = (await reader.ReadLineAsync())!.Split(' ')[1];
                var authorization = "";
                while (await reader.ReadLineAsync() is { Length: > 0 } header)
                    if (header.StartsWith("Authorization: ", StringComparison.OrdinalIgnoreCase)) authorization = header[15..];
                Func<Connection, Task>? step;
                lock (_requests)
                {
                    _requests.Add($"{path} | {authorization}");
                    _steps.TryDequeue(out step);
                }
                var connection = new Connection(stream);
                if (step != null) await step(connection);
                else { await connection.StartAsync(); await connection.HoldAsync(); }
            }
        }
        catch { /* the listener hung up */ }
        finally { Interlocked.Decrement(ref OpenConnections); }
    }

    public void Dispose() => _listener.Stop();

    public sealed class Connection(NetworkStream stream)
    {
        public Task RefuseAsync(int status) => WriteAsync($"HTTP/1.1 {status} No\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        /// <summary>Answers 200, then sends the lines.</summary>
        public async Task StartAsync(params string[] lines)
        {
            await WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: application/x-ndjson; charset=utf-8\r\nTransfer-Encoding: chunked\r\n\r\n");
            await SendAsync(Open);
            await SendAsync(lines);
        }

        public async Task SendAsync(params string[] lines)
        {
            foreach (var line in lines)
            {
                var bytes = Encoding.UTF8.GetBytes(line + "\n");
                await WriteAsync($"{bytes.Length:x}\r\n");
                await stream.WriteAsync(bytes);
                await WriteAsync("\r\n");
            }
        }

        /// <summary>Stays open until the other side hangs up.</summary>
        public async Task HoldAsync()
        {
            var buffer = new byte[1];
            while (await stream.ReadAsync(buffer) > 0) { }
        }

        private async Task WriteAsync(string text) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text));
    }
}
