using System;
using System.Text.Json;

namespace ClaudeUsageMonitor.Services;

/// <summary>Where the answers come in. Read from the followup skill's config.json.</summary>
public sealed record FollowupConfig(string NtfyUrl, string ReplyTopic, string Token);

/// <summary>The parts of Claude Followup that need no network or files, so they can be tested alone.</summary>
public static class FollowupProtocol
{
    public static bool TryParseConfig(string json, out FollowupConfig config)
    {
        config = new FollowupConfig("", "", "");
        try
        {
            using var doc = JsonDocument.Parse(json);
            var url = Text(doc.RootElement, "ntfyUrl").TrimEnd('/');
            var topic = Text(doc.RootElement, "replyTopic");
            var token = Text(doc.RootElement, "token");
            if (url == "" || topic == "" || token == "") return false;
            config = new FollowupConfig(url, topic, token);
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>One line of ntfy's stream. True for messages, false for "open", "keepalive" and anything else.</summary>
    public static bool TryParseLine(string line, out string id, out string message)
    {
        id = message = "";
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (Text(doc.RootElement, "event") != "message") return false;
            id = Text(doc.RootElement, "id");
            message = Text(doc.RootElement, "message");
            return id != "" && message != "";
        }
        catch (JsonException) { return false; }
    }

    /// <param name="since">"all", or the id of the last message already handled.</param>
    public static string StreamUrl(FollowupConfig config, string since) =>
        $"{config.NtfyUrl}/{Uri.EscapeDataString(config.ReplyTopic)}/json?since={Uri.EscapeDataString(since)}";

    /// <summary>5, 10, 20, 40, then 60 seconds.</summary>
    public static TimeSpan RetryDelay(int failures) =>
        TimeSpan.FromSeconds(Math.Min(60, 5 * Math.Pow(2, failures - 1)));

    private static string Text(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()!.Trim() : "";
}
