using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUsage;

/// <summary>
/// Runs when Claude Code invokes the exe as (part of) its status line command.
/// Claude Code sends a JSON payload on stdin whose documented <c>rate_limits</c> field holds
/// the 5-hour and 7-day usage (https://code.claude.com/docs/en/statusline).
///
///   claude-usage-bridge.exe | your-statusline-cmd   -> saves usage, passes stdin through unchanged
///   claude-usage-bridge.exe --print                 -> saves usage, prints a short status line itself
///
/// It must never break the user's status line, so every failure is swallowed and stdin is
/// always forwarded byte for byte.
/// </summary>
internal static class StatusLineBridge
{
    public static int Run(string[] args)
    {
        byte[] input;
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var ms = new MemoryStream();
            stdin.CopyTo(ms);
            input = ms.ToArray();
        }
        catch
        {
            return 0;
        }

        var print = Array.Exists(args, a => a is "--print" or "-p");
        string? summary = null;
        JsonDocument? doc = null;

        try
        {
            doc = JsonDocument.Parse(input);
            if (doc.RootElement.TryGetProperty("rate_limits", out var rl) && rl.ValueKind == JsonValueKind.Object)
            {
                summary = Summarize(rl);
                try
                {
                    Save(rl, doc.RootElement.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null);
                }
                catch
                {
                    // Never let a locked or unwritable file affect the status line.
                }
            }
        }
        catch
        {
            // Not JSON or no rate limits (API-key users, before the first response): nothing to save.
        }
        finally
        {
            doc?.Dispose();
        }

        try
        {
            using var stdout = Console.OpenStandardOutput();
            var output = print ? Encoding.UTF8.GetBytes((summary ?? string.Empty) + "\n") : input;
            stdout.Write(output, 0, output.Length);
            stdout.Flush();
        }
        catch
        {
        }

        return 0;
    }

    private static void Save(JsonElement incoming, string? sessionId)
    {
        var path = AppInfo.DataFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        JsonObject? existing = null;
        try
        {
            if (File.Exists(path))
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                existing = JsonNode.Parse(fs) as JsonObject;
            }
        }
        catch
        {
            existing = null;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var data = Merge(existing, JsonNode.Parse(incoming.GetRawText())!.AsObject(), sessionId, now);

        // Write-then-rename so the extension never reads a half-written file.
        var tmp = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        try
        {
            File.WriteAllText(tmp, data.ToJsonString());
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(tmp);
            }
            catch
            {
            }
        }
    }

    private const long ForgetSessionsAfter = 7 * 24 * 3600;

    /// <summary>
    /// Several Claude Code sessions can be open at once, and an idle one keeps redrawing its status
    /// line with the numbers it last saw, which may be out of date. Usage can't be trusted to only
    /// go up (a usage reset or a switch to another account lowers it), so instead the file
    /// remembers what each session last reported and when that last changed. A session whose
    /// numbers changed has news; one repeating the same numbers is only redrawing. The saved
    /// reading is replaced only by one that changed more recently, or by a newer reading from the
    /// session that wrote it.
    /// </summary>
    internal static JsonObject Merge(JsonObject? existing, JsonObject incoming, string? sessionId, long now)
    {
        var sessions = existing?["sessions"] as JsonObject ?? new JsonObject();
        var savedLimits = existing?["rate_limits"] as JsonObject;
        var savedChanged = existing?["changed"]?.GetValue<long>() ?? 0;
        var savedSource = existing?["source"]?.GetValue<string>();

        long incomingChanged;
        if (sessionId is null)
        {
            incomingChanged = now;
        }
        else
        {
            var previous = sessions[sessionId] as JsonObject;
            if (previous?["rate_limits"] is JsonObject prevLimits)
            {
                incomingChanged = SameReading(prevLimits, incoming) ? previous["changed"]?.GetValue<long>() ?? 0 : now;
            }
            else
            {
                // First time this session is seen. Without a history its numbers could be a stale
                // redraw, so they only win against a saved reading that is just as unknown, or
                // when the reading itself shows that it is the newer one.
                var sourceSeen = savedSource is not null ? sessions[savedSource]?["seen"]?.GetValue<long>() ?? 0 : 0;
                incomingChanged = savedLimits is null || IsNewer(savedLimits, incoming, now - sourceSeen > SourceSilentAfter) ? now : 0;
            }

            sessions[sessionId] = new JsonObject
            {
                ["rate_limits"] = incoming.DeepClone(),
                ["changed"] = incomingChanged,
                ["seen"] = now,
            };
        }

        foreach (var stale in sessions.Where(kv => now - (kv.Value?["seen"]?.GetValue<long>() ?? 0) > ForgetSessionsAfter).Select(kv => kv.Key).ToList())
        {
            sessions.Remove(stale);
        }

        // On a tie (two sessions neither of which has changed yet) keep the session that wrote the
        // saved reading, so the Dock doesn't flip between them.
        var take = savedLimits is null || incomingChanged > savedChanged ||
                   (incomingChanged == savedChanged && (savedSource is null || savedSource == sessionId));
        return new JsonObject
        {
            ["updated"] = now,
            ["rate_limits"] = take ? incoming.DeepClone() : savedLimits!.DeepClone(),
            ["changed"] = take ? incomingChanged : savedChanged,
            ["source"] = take ? sessionId : savedSource,
            ["sessions"] = sessions.DeepClone(),
        };
    }

    /// <summary>A session that wrote the saved reading and has not reported for this long is taken to be closed or idle.</summary>
    private const long SourceSilentAfter = 10 * 60;

    /// <summary>
    /// Whether a reading from a session with no history is newer than the saved one. Reset times
    /// only move forward, so a later reset time means a window has rolled over since the saved
    /// reading was taken. Without that, the saved reading is kept while its session is still
    /// reporting. Once that session has gone quiet nothing would ever correct the saved numbers,
    /// so a different reading wins unless one of its windows is older than the saved one.
    /// </summary>
    private static bool IsNewer(JsonObject saved, JsonObject incoming, bool sourceSilent)
    {
        if (SameReading(saved, incoming))
        {
            return false;
        }

        var later = false;
        var earlier = false;
        foreach (var (name, node) in incoming)
        {
            if (node is JsonObject x && saved[name] is JsonObject y &&
                Num(x, "resets_at") is { } incomingReset && Num(y, "resets_at") is { } savedReset)
            {
                later |= incomingReset - savedReset > 60;
                earlier |= savedReset - incomingReset > 60;
            }
        }

        return later || (sourceSilent && !earlier);
    }

    /// <summary>Same percentages and reset times (which can jitter by a second between responses).</summary>
    private static bool SameReading(JsonObject a, JsonObject b)
    {
        foreach (var name in a.Select(kv => kv.Key).Union(b.Select(kv => kv.Key)))
        {
            var x = a[name] as JsonObject;
            var y = b[name] as JsonObject;
            if (x is null || y is null)
            {
                if (x is not null || y is not null)
                {
                    return false;
                }

                continue;
            }

            if (Num(x, "used_percentage") != Num(y, "used_percentage") ||
                Math.Abs((Num(x, "resets_at") ?? 0) - (Num(y, "resets_at") ?? 0)) > 60)
            {
                return false;
            }
        }

        return true;
    }

    private static double? Num(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static string Summarize(JsonElement rl)
    {
        static string Part(JsonElement rl, string key, string label) =>
            rl.TryGetProperty(key, out var w) && w.ValueKind == JsonValueKind.Object &&
            w.TryGetProperty("used_percentage", out var p) && p.ValueKind == JsonValueKind.Number
                ? $"{label} {Math.Round(p.GetDouble()).ToString(CultureInfo.InvariantCulture)}%"
                : string.Empty;

        var five = Part(rl, "five_hour", "5h");
        var week = Part(rl, "seven_day", "7d");
        return five.Length > 0 && week.Length > 0 ? $"{five} | {week}" : five + week;
    }
}
