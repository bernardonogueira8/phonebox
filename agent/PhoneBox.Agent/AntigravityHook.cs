using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// Antigravity integration: a PreToolUse hook in ~/.gemini/config/hooks.json posts mutating and external tool calls
/// (shell commands, file writes/edits, MCP calls, browser actions) to this agent, which shows an Allow / Deny card on
/// the paired phone and returns the decision as JSON on stdout. No answer (no phone, switch off, timeout, unknown
/// input shape, or any error) produces empty output so Antigravity fails open to its own prompt.
/// <para>
/// Hook contract: https://antigravity.google/docs/hooks
/// </para>
/// </summary>
public static class AntigravityHook
{
    public const string Endpoint = "/api/hooks/antigravity/permission";
    public const string StopEndpoint = "/api/hooks/antigravity/stop";
    public const string ContinuedEndpoint = "/api/hooks/antigravity/continued";
    public const string HookKey = "phonebox-approvals";
    internal const string ReplyTitle = "Antigravity finished: reply";
    internal const string DefaultMatcher = "run_command|write_file|edit_file|call_mcp_tool|mcp_.*|browser_.*|manage_task|schedule";

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string HooksPath = Path.Combine(Home, ".gemini", "config", "hooks.json");

    /// <summary>Handles one PreToolUse hook call; returns the JSON for the hook to print, or null to fail open.</summary>
    public static async Task<object?> HandleAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted)
    {
        if (!cfg.Get().Antigravity.PhoneApprovals || ToPermissionRequest(input) is not { } request) return null;
        // without an answer Antigravity may run it by a saved permission, so a request the phone cannot show whole is asked there
        if (ClaudeHook.TooLongForPhone(request))
        {
            approvals.Skipped("Antigravity", "the request is too long for the phone's card; Antigravity asks");
            return new { decision = "force_ask", reason = "PhoneBox: this request is too long to be shown whole on the phone." };
        }
        var decision = await ClaudeHook.DecideAsync(request, cfg, approvals, sessions, aborted, "Antigravity", "antigravity:", allowQuestions: false);
        return Output(decision);
    }

    /// <summary>
    /// Antigravity's PreToolUse stdout JSON for a phone decision:
    /// - "auto_approve" approves the tool call when Antigravity's default policy would otherwise prompt (while honoring
    ///   explicit user-configured rules); "allow" alone still delegates to normal permission prompts.
    /// - "deny" hard-blocks execution with a reason.
    /// - null produces empty stdout so Antigravity fails open to its own prompt.
    /// </summary>
    internal static object? Output(string? decision) => decision switch
    {
        "allow" or "always" => new { decision = "auto_approve" },
        "deny" => new
        {
            decision = "deny",
            reason = "Denied from the PhoneBox panel.",
        },
        _ => null,
    };

    /// <summary>
    /// Stop hook: with Reply from the phone on, the end of an idle Antigravity turn becomes a card with a text field
    /// on the phone. A typed reply goes back as {"decision":"continue","reason":…}. No reply (off, not idle, Done,
    /// timeout, or any error) returns null so Antigravity stops as usual.
    /// </summary>
    public static async Task<object?> HandleStopAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor? sessions, CancellationToken aborted, string? homeDir = null)
    {
        var settings = cfg.Get();
        if (!settings.Antigravity.ReplyOnStop) return null;
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (Str(input, "hookEventName") != "Stop") return null;
        if (Str(input, "conversationId") is not { Length: > 0 } conversationId || string.IsNullOrWhiteSpace(conversationId)) return null;
        if (!input.TryGetProperty("fullyIdle", out var idleProp) || idleProp.ValueKind != JsonValueKind.True) return null;
        if (Str(input, "terminationReason") != "NO_TOOL_CALL") return null;
        if (settings.Claude.OnlyWhenAway && Idle.Seconds() < 60)
        {
            approvals.Skipped("Antigravity", "the computer is in use (Only when I am away)");
            return null;
        }

        approvals.Withdraw("Antigravity", conversationId, exceptTool: ReplyTitle);

        var cwd = ExtractCwd(input);
        var session = sessions?.Snapshot().FirstOrDefault(s => s.Id == "antigravity:" + conversationId);
        var untitledProject = !string.IsNullOrWhiteSpace(session?.Project) ? session.Project
            : ApprovalApi.FolderName(cwd) ?? "";
        var project = session?.Title is { Length: > 0 } title ? title
            : !string.IsNullOrWhiteSpace(untitledProject) ? untitledProject
            : ClaudeHook.ProjectName(cwd, homeDir);
        if (string.IsNullOrWhiteSpace(project)) project = "Antigravity";

        var last = settings.Antigravity.ShareConversation
            ? AntigravityTranscript.ReadLastAssistantMessage(conversationId, homeDir)
            : null;
        var detail = last is { Length: > 0 }
            ? last
            : "Antigravity finished its turn. Type or dictate what it should do next, or tap Done.";

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var shownCwd = cwd.Length <= 1000 ? cwd : "…" + cwd[^999..];
        var a = new Approval(
            Id: ApprovalStore.NewId(),
            Source: "Antigravity",
            Session: conversationId,
            Project: project,
            Cwd: shownCwd,
            Tool: ReplyTitle,
            Detail: detail,
            Description: null,
            CreatedAt: now,
            ExpiresAt: now + Math.Clamp(settings.Claude.TimeoutSec, 10, 3600) * 1000L,
            Kind: "question",
            Custom: true,
            Reply: true,
            UntitledProject: untitledProject.Length > 0 ? untitledProject : null);
        var answer = await approvals.AskAsync(a, aborted);
        return answer is { Length: > 0 } ? new { decision = "continue", reason = answer } : null;
    }

    /// <summary>
    /// PostToolUse hook: when a tool runs, any pending non-reply approval card for this conversation was already
    /// handled on the computer and can be withdrawn from the phone (reply cards stay).
    /// </summary>
    public static int Continued(JsonElement input, ApprovalStore approvals)
    {
        if (input.ValueKind != JsonValueKind.Object || Str(input, "hookEventName") != "PostToolUse") return 0;
        var conversationId = Str(input, "conversationId") ?? "";
        if (conversationId.Length == 0) return 0;
        return approvals.Withdraw("Antigravity", conversationId, exceptTool: ReplyTitle);
    }

    private static string ExtractCwd(JsonElement input) =>
        (Str(input, "cwd") is { Length: > 0 } c ? c
            : input.TryGetProperty("workspacePaths", out var roots) && roots.ValueKind == JsonValueKind.Array
              && roots.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString() ?? "" : "").Trim();

    /// <summary>
    /// Translates an Antigravity PreToolUse stdin payload into the PermissionRequest shape the shared approval flow
    /// reads (tool_name, tool_input, cwd, session_id). Never reads or forwards lastUserInput or transcriptPath.
    /// Returns null on any missing or unrecognized shape so the hook fails open.
    /// </summary>
    internal static JsonElement? ToPermissionRequest(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (Str(input, "hookEventName") != "PreToolUse") return null;
        if (!input.TryGetProperty("toolCall", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object) return null;
        if (Str(toolCall, "name") is not { Length: > 0 } name) return null;

        var cwd = ExtractCwd(input);

        var args = toolCall.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;

        var request = new JsonObject
        {
            ["cwd"] = cwd,
            ["session_id"] = Str(input, "conversationId") ?? "",
        };

        switch (name)
        {
            case "run_command":
                if (Str(args, "CommandLine") is not { Length: > 0 } command) return null;
                request["tool_name"] = "Bash";
                request["tool_input"] = new JsonObject { ["command"] = command };
                break;

            case "write_file":
                if (Str(args, "Path") is not { Length: > 0 } writePath) return null;
                var writeInput = new JsonObject { ["file_path"] = writePath };
                if (Str(args, "Content") is { } content) writeInput["content"] = content;
                request["tool_name"] = "Write";
                request["tool_input"] = writeInput;
                break;

            case "edit_file":
                if (Str(args, "Path") is not { Length: > 0 } editPath) return null;
                var editInput = new JsonObject { ["file_path"] = editPath };
                if (Str(args, "Replacement") is { } replacement) editInput["new_string"] = replacement;
                else if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("Edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
                {
                    var mapped = new JsonArray();
                    foreach (var e in edits.EnumerateArray())
                    {
                        if (Str(e, "Replacement") is { } rep)
                            mapped.Add(new JsonObject { ["new_string"] = rep });
                    }
                    if (mapped.Count > 0) editInput["edits"] = mapped;
                }
                request["tool_name"] = "Edit";
                request["tool_input"] = editInput;
                break;

            case "call_mcp_tool":
                var server = Str(args, "ServerName") ?? "mcp";
                var tool = Str(args, "ToolName") ?? "tool";
                request["tool_name"] = $"mcp__{server}__{tool}";
                request["tool_input"] = McpArguments(args);
                break;

            default:
                request["tool_name"] = name;
                request["tool_input"] = args.ValueKind == JsonValueKind.Object
                    ? JsonNode.Parse(args.GetRawText()) as JsonObject ?? new JsonObject()
                    : new JsonObject();
                break;
        }

        return JsonSerializer.SerializeToElement(request);
    }

    private static JsonObject McpArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("Arguments", out var m)) return new JsonObject();
        if (m.ValueKind == JsonValueKind.Object) return JsonNode.Parse(m.GetRawText()) as JsonObject ?? new JsonObject();
        if (m.ValueKind != JsonValueKind.String) return new JsonObject();
        var text = m.GetString() ?? "";
        try { if (JsonNode.Parse(text) is JsonObject obj) return obj; }
        catch (JsonException) { }
        return new JsonObject { ["input"] = text };
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------------------------------------------------------------- install / remove the hook in ~/.gemini/config/hooks.json

    /// <summary>
    /// Antigravity executes command hooks via sh on macOS/Linux and cmd.exe on Windows. Both exit 0 with empty stdout
    /// when PhoneBox is closed or unreachable so Antigravity fails open without logging a hook failure.
    /// </summary>
    internal static string HookCommand(int port, bool windows) => HookCommand(port, windows, Endpoint);

    internal static string HookCommand(int port, bool windows, string endpoint) => windows
        ? $"curl.exe -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\" || exit /b 0"
        : $"curl -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\" || exit 0";

    public static object Status() => Status(HooksPath);

    internal static object Status(string path) => new { installed = Installed(path), path };

    public static bool Installed() => Installed(HooksPath);

    internal static bool Installed(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var root = JsonNode.Parse(SharedFile.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return root is JsonObject obj && HasOurs(obj);
        }
        catch { return false; }
    }

    internal static bool IsOurs(JsonNode? hook) =>
        ClaudeHook.IsOurs(hook, Endpoint)
        || ClaudeHook.IsOurs(hook, StopEndpoint)
        || ClaudeHook.IsOurs(hook, ContinuedEndpoint);

    private static bool HasOurs(JsonObject root)
    {
        foreach (var (_, entry) in root)
        {
            if (entry is not JsonObject hookSpec) continue;
            foreach (var ev in new[] { "PreToolUse", "PostToolUse" })
            {
                if (hookSpec[ev] is not JsonArray groups) continue;
                foreach (var group in groups)
                {
                    if (group is JsonObject g && g["hooks"] is JsonArray handlers && handlers.Any(IsOurs))
                        return true;
                }
            }
            if (hookSpec["Stop"] is JsonArray stopHandlers && stopHandlers.Any(IsOurs))
                return true;
        }
        return false;
    }

    public static string? Configure(bool install, int port, int timeoutSec) =>
        Configure(install, port, timeoutSec, HooksPath, OperatingSystem.IsWindows());

    /// <summary>
    /// Installs or removes the PhoneBox PreToolUse, PostToolUse, and Stop hook entry (<see cref="HookKey"/>) in
    /// ~/.gemini/config/hooks.json, preserving every other hook and writing a .phonebox.bak backup first.
    /// Returns an error message, or null on success.
    /// </summary>
    internal static string? Configure(bool install, int port, int timeoutSec, string path, bool windows)
    {
        try
        {
            JsonObject root;
            string? text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { text = null; }

            if (!install && (text is null || string.IsNullOrWhiteSpace(text))) return null;

            if (text is not null)
            {
                if (string.IsNullOrWhiteSpace(text)) root = new JsonObject();
                else
                {
                    root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                           ?? throw new InvalidDataException("hooks.json is not a JSON object");
                    if (!install && !HasOurs(root) && root[HookKey] is null) return null;
                    AppPaths.WriteAllTextPrivate(path + ".phonebox.bak", text);
                }
            }
            else root = new JsonObject();

            // Remove any existing PhoneBox hook entry (ours by key or any handler posting to our endpoints).
            root.Remove(HookKey);
            foreach (var key in root.Select(kv => kv.Key).ToList())
            {
                if (root[key] is not JsonObject spec) continue;
                var removedFromSpec = false;
                foreach (var ev in new[] { "PreToolUse", "PostToolUse" })
                {
                    if (spec[ev] is not JsonArray groups) continue;
                    var removedFromEvent = false;
                    foreach (var group in groups.ToList())
                    {
                        if (group is not JsonObject g || g["hooks"] is not JsonArray handlers) continue;
                        var ours = handlers.Where(IsOurs).ToList();
                        if (ours.Count == 0) continue;
                        foreach (var h in ours) handlers.Remove(h);
                        removedFromEvent = true;
                        removedFromSpec = true;
                        if (handlers.Count == 0) groups.Remove(group);
                    }
                    if (removedFromEvent && groups.Count == 0) spec.Remove(ev);
                }
                if (spec["Stop"] is JsonArray stopHandlers)
                {
                    var ours = stopHandlers.Where(IsOurs).ToList();
                    if (ours.Count > 0)
                    {
                        foreach (var h in ours) stopHandlers.Remove(h);
                        removedFromSpec = true;
                        if (stopHandlers.Count == 0) spec.Remove("Stop");
                    }
                }
                if (removedFromSpec && spec.Count == 0) root.Remove(key);
            }

            if (install)
            {
                var waitTimeout = Math.Clamp(timeoutSec, 10, 3600) + 15;
                root[HookKey] = new JsonObject
                {
                    ["PreToolUse"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["matcher"] = DefaultMatcher,
                            ["hooks"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "command",
                                    ["command"] = HookCommand(port, windows, Endpoint),
                                    // the phone's time to answer plus a margin, so Antigravity does not time out first
                                    ["timeout"] = waitTimeout,
                                },
                            },
                        },
                    },
                    ["PostToolUse"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["matcher"] = DefaultMatcher,
                            ["hooks"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "command",
                                    ["command"] = HookCommand(port, windows, ContinuedEndpoint),
                                    ["timeout"] = 10,
                                },
                            },
                        },
                    },
                    ["Stop"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "command",
                            ["command"] = HookCommand(port, windows, StopEndpoint),
                            ["timeout"] = waitTimeout,
                        },
                    },
                };
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
            try { File.Move(tmp, path, overwrite: true); }
            catch
            {
                try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
}
