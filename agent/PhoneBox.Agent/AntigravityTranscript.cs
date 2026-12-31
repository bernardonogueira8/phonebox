using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Reads the end of an Antigravity conversation from its transcript,
/// ~/.gemini/antigravity/brain/&lt;convId&gt;/.system_generated/logs/transcript.jsonl (or antigravity-cli),
/// for the session details on the phone and the last reply on Reply-on-Stop cards. Read-only, local, and only
/// used when the user has switched on Antigravity "Share conversation". Never reads or forwards thinking blocks.
/// </summary>
public static partial class AntigravityTranscript
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal const int TailBytes = 4 * 1024 * 1024;
    internal const int MaxLineChars = 2 * 1024 * 1024;
    internal const int MaxMessages = 30;
    internal const int MaxSteps = 12;
    internal const int MaxTextChars = 4000;
    internal const int MaxReplyChars = 3000;
    internal const int MaxCachedFiles = 8;
    internal const int CacheIdleSeconds = 60;
    private const int MaxDetailChars = 80;

    private sealed record CacheEntry(long Length, DateTime Written, ConversationView View, DateTime Used, string ConvId);
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();
    internal static bool IsCached(string path) => Cache.ContainsKey(path);

    private static ConversationView Empty => new([], []);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{8,64}\z")]
    private static partial Regex ConvIdPattern();

    /// <summary>
    /// Drops cached chat text that can no longer be asked for: sessions that are no longer live, when the setting
    /// goes off, or entries idle longer than <see cref="CacheIdleSeconds"/>.
    /// </summary>
    public static void Trim(IEnumerable<string> runningConvIds, bool enabled, DateTime? now = null)
    {
        if (Cache.IsEmpty) return;
        var ids = enabled ? runningConvIds.ToHashSet(StringComparer.Ordinal) : [];
        var t = now ?? DateTime.UtcNow;
        foreach (var (key, entry) in Cache)
            if (!ids.Contains(entry.ConvId) || (t - entry.Used).TotalSeconds > CacheIdleSeconds)
                Cache.TryRemove(key, out _);
    }

    /// <summary>Extracts the conversation id from .../brain/&lt;convId&gt;/.system_generated/logs/transcript.jsonl.</summary>
    internal static string ConvIdFromPath(string path)
    {
        var logsDir = Path.GetDirectoryName(path);
        if (logsDir is not null && string.Equals(Path.GetFileName(logsDir), "logs", StringComparison.OrdinalIgnoreCase))
        {
            var sysGen = Path.GetDirectoryName(logsDir);
            if (sysGen is not null && string.Equals(Path.GetFileName(sysGen), ".system_generated", StringComparison.OrdinalIgnoreCase))
            {
                var convDir = Path.GetDirectoryName(sysGen);
                if (convDir is not null && Path.GetFileName(convDir) is { Length: > 0 } id)
                    return id;
            }
        }
        return Path.GetFileNameWithoutExtension(path);
    }

    /// <summary>
    /// Finds the transcript for a validated conversation id under ~/.gemini/antigravity or ~/.gemini/antigravity-cli.
    /// If both exist, returns the newer by LastWriteTimeUtc. Rejects path traversal and invalid ids.
    /// </summary>
    public static string? FindFile(string convId, string? homeDir = null)
    {
        if (string.IsNullOrEmpty(convId) || !ConvIdPattern().IsMatch(convId)) return null;
        var home = homeDir ?? Home;
        var appPath = Path.Combine(home, ".gemini", "antigravity", "brain", convId, ".system_generated", "logs", "transcript.jsonl");
        var cliPath = Path.Combine(home, ".gemini", "antigravity-cli", "brain", convId, ".system_generated", "logs", "transcript.jsonl");
        try
        {
            var appExists = File.Exists(appPath);
            var cliExists = File.Exists(cliPath);
            if (appExists && cliExists)
                return File.GetLastWriteTimeUtc(cliPath) > File.GetLastWriteTimeUtc(appPath) ? cliPath : appPath;
            if (appExists) return appPath;
            if (cliExists) return cliPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// The answer to the phone's request for one Antigravity session. With the setting off it carries no text at all;
    /// otherwise only an Antigravity session the monitor sees running is read.
    /// </summary>
    public static object ForPhone(bool enabled, IReadOnlyList<AgentSession> running, string id, string? homeDir = null)
    {
        Trim(
            running
                .Where(s => s.Tool == "antigravity" && s.Id.StartsWith("antigravity:", StringComparison.Ordinal))
                .Select(s => s.Id["antigravity:".Length..]),
            enabled);
        if (!enabled) return new { enabled = false };
        if (!id.StartsWith("antigravity:", StringComparison.Ordinal))
            return new { enabled = true, messages = Array.Empty<ConversationMessage>(), steps = Array.Empty<ConversationStep>() };
        var live = running.FirstOrDefault(s => s.Id == id && s.Tool == "antigravity");
        var file = live is null ? null : FindFile(id["antigravity:".Length..], homeDir);
        var view = file is null ? Empty : Read(file);
        return new { enabled = true, messages = view.Messages, steps = view.Steps };
    }

    /// <summary>Reads the last assistant reply for a validated conversation id, capped at <see cref="MaxReplyChars"/>.</summary>
    public static string? ReadLastAssistantMessage(string convId, string? homeDir = null)
    {
        var file = FindFile(convId, homeDir);
        if (file is null) return null;
        var view = Read(file);
        for (var i = view.Messages.Count - 1; i >= 0; i--)
        {
            if (view.Messages[i].Role == "assistant" && !string.IsNullOrWhiteSpace(view.Messages[i].Text))
                return TrimAndCap(view.Messages[i].Text, MaxReplyChars);
        }
        return null;
    }

    public static ConversationView Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Empty;
            if (Cache.TryGetValue(path, out var hit) && hit.Length == info.Length && hit.Written == info.LastWriteTimeUtc)
            {
                Cache[path] = hit with { Used = DateTime.UtcNow };
                return hit.View;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            var start = Math.Max(0, length - TailBytes);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = new byte[length - start];
            var read = 0;
            while (read < buf.Length)
            {
                var n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            var text = Encoding.UTF8.GetString(buf, 0, read);
            if (start == 0 && text.StartsWith('\uFEFF')) text = text[1..];
            var view = Parse(text.Split('\n').Skip(start > 0 ? 1 : 0)); // a seek cuts the first line
            Cache[path] = new CacheEntry(length, info.LastWriteTimeUtc, view, DateTime.UtcNow, ConvIdFromPath(path));
            foreach (var other in Cache.Where(kv => kv.Key != path).OrderBy(kv => kv.Value.Used).Take(Math.Max(0, Cache.Count - MaxCachedFiles)))
                Cache.TryRemove(other.Key, out _);
            return view;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Empty; }
    }

    internal static ConversationView Parse(IEnumerable<string> lines)
    {
        var messages = new List<ConversationMessage>();
        var steps = new List<ConversationStep>();

        void FinishRunningSteps()
        {
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                if (!steps[i].Running) continue;
                steps[i] = steps[i] with { Running = false };
            }
        }

        foreach (var line in lines)
        {
            if (line.Length is 0 or > MaxLineChars || string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = doc.RootElement;
                if (rec.ValueKind != JsonValueKind.Object) continue;
                var type = Str(rec, "type");
                var at = Millis(Str(rec, "created_at"));

                switch (type)
                {
                    case "USER_INPUT":
                        FinishRunningSteps();
                        if (Str(rec, "content") is { } userContent && !string.IsNullOrWhiteSpace(userContent))
                            messages.Add(new ConversationMessage("user", TrimAndCap(userContent, MaxTextChars), at));
                        break;

                    case "PLANNER_RESPONSE":
                        // Never read "thinking".
                        FinishRunningSteps();
                        if (Str(rec, "content") is { } assistantContent && !string.IsNullOrWhiteSpace(assistantContent))
                            messages.Add(new ConversationMessage("assistant", TrimAndCap(assistantContent, MaxTextChars), at));
                        if (rec.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind == JsonValueKind.Array)
                        {
                            var running = Str(rec, "status") == "RUNNING";
                            foreach (var tc in toolCalls.EnumerateArray())
                            {
                                if (tc.ValueKind != JsonValueKind.Object) continue;
                                var rawName = Str(tc, "name");
                                if (string.IsNullOrWhiteSpace(rawName)) continue;
                                var name = Sanitize(rawName, MaxDetailChars);
                                if (name.Length == 0) continue;
                                var args = tc.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
                                steps.Add(new ConversationStep(name, Detail(rawName.Trim(), args), at, running));
                            }
                        }
                        break;

                    case "GENERIC" or "SYSTEM_MESSAGE" or "ERROR_MESSAGE":
                        FinishRunningSteps();
                        break;
                }
            }
            catch (JsonException) { /* a line still being written */ }
        }

        return new ConversationView(
            messages.Skip(Math.Max(0, messages.Count - MaxMessages)).ToList(),
            steps.Skip(Math.Max(0, steps.Count - MaxSteps)).ToList());
    }

    /// <summary>Privacy-safe detail for a tool call step: file basename, command program token, or MCP server / tool.</summary>
    internal static string? Detail(string tool, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;
        switch (tool)
        {
            case "read_file" or "write_file" or "edit_file":
                var path = UnwrapArg(args, "Path");
                if (string.IsNullOrWhiteSpace(path)) return null;
                var fileName = Path.GetFileName(path.Replace('\\', '/').TrimEnd('/'));
                if (string.IsNullOrWhiteSpace(fileName)) return null;
                var cleanFile = Sanitize(fileName, MaxDetailChars);
                return cleanFile.Length > 0 ? cleanFile : null;

            case "run_command":
                return FirstCommandToken(UnwrapArg(args, "CommandLine"));

            case "call_mcp_tool":
                var server = UnwrapArg(args, "ServerName")?.Trim();
                var toolName = UnwrapArg(args, "ToolName")?.Trim();
                if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(toolName)) return null;
                var cleanMcp = Sanitize($"{server} / {toolName}", MaxDetailChars);
                return cleanMcp.Length > 0 ? cleanMcp : null;

            default:
                return null;
        }
    }

    /// <summary>Reads a string argument, unwrapping one layer of JSON string quoting when Antigravity encodes it inside a string.</summary>
    internal static string? UnwrapArg(JsonElement args, string key)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(key, out var v) || v.ValueKind != JsonValueKind.String)
            return null;
        var raw = v.GetString();
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            try { return JsonSerializer.Deserialize<string>(raw) ?? raw; }
            catch (JsonException) { return raw; }
        }
        return raw;
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*=")]
    private static partial Regex EnvAssignmentPattern();

    /// <summary>Extracts only the first command token, skipping leading env assignments and stripping quotes/directory path (never flags or arguments).</summary>
    internal static string? FirstCommandToken(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return null;
        var span = commandLine.AsSpan();
        while (true)
        {
            span = span.TrimStart();
            if (span.IsEmpty) return null;
            string token;
            if (span[0] is '"' or '\'')
            {
                var q = span[0];
                var end = span[1..].IndexOf(q);
                if (end < 0) return null; // unterminated quote: never leak trailing text
                token = span.Slice(1, end).ToString();
                token = token.Trim().Trim('"', '\'');
                if (token.Length == 0) return null;
                var quotedBase = Path.GetFileName(token.Replace('\\', '/').TrimEnd('/'));
                var quotedClean = Sanitize(quotedBase.Length > 0 ? quotedBase : token, MaxDetailChars);
                return quotedClean.Length > 0 ? quotedClean : null;
            }
            var stop = 0;
            while (stop < span.Length && !char.IsWhiteSpace(span[stop]) && span[stop] is not (';' or '&' or '|')) stop++;
            token = span[..stop].ToString().Trim();
            if (token.Length == 0) return null;
            if (EnvAssignmentPattern().IsMatch(token))
            {
                span = span[stop..];
                continue;
            }
            var baseName = Path.GetFileName(token.Replace('\\', '/').TrimEnd('/'));
            var clean = Sanitize(baseName.Length > 0 ? baseName : token, MaxDetailChars);
            return clean.Length > 0 ? clean : null;
        }
    }

    /// <summary>Trims whitespace and caps to <paramref name="max"/> UTF-16 code units without splitting surrogate pairs.</summary>
    internal static string TrimAndCap(string raw, int max)
    {
        var text = raw.Trim();
        if (text.Length <= max) return text;
        if (max <= 0) return "";
        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..cut] + "…";
    }

    private static string Sanitize(string raw, int max)
    {
        var sb = new StringBuilder(Math.Min(raw.Length, max + 16));
        foreach (var c in raw)
        {
            if (char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format) continue;
            sb.Append(c);
        }
        return TrimAndCap(sb.ToString(), max);
    }

    private static long Millis(string? iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : 0L;

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
