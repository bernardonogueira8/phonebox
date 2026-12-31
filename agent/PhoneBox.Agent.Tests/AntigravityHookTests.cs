using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>Antigravity PreToolUse hook tests (#1244, #215), using a real captured anonymized hook payload.</summary>
[Collection("Approval request expiry")] // shares the static PhoneLastSeen with the other approval tests
public sealed class AntigravityHookTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-antigravity-hook-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    // Real PreToolUse payload captured from Antigravity CLI, with personal paths and IDs replaced.
    private const string CapturedRunCommand = """
        {
          "artifactDirectoryPath": "/home/dev/.gemini/antigravity-cli/brain/11111111-2222-3333-4444-555555555555",
          "conversationId": "11111111-2222-3333-4444-555555555555",
          "cwd": "/home/dev/demo-project",
          "hookEventName": "PreToolUse",
          "lastUserInput": "Run the test suite and check secret prompt text",
          "modelName": "gemini-4-neon-high",
          "rootConversationId": "11111111-2222-3333-4444-555555555555",
          "stepIdx": 2,
          "toolCall": {
            "args": {
              "CommandLine": "npm test",
              "WaitMsBeforeAsync": 5000,
              "toolSummary": "Run unit tests"
            },
            "id": "call_11392606291978704064",
            "name": "run_command"
          },
          "transcriptPath": "/home/dev/.gemini/antigravity-cli/brain/11111111-2222-3333-4444-555555555555/.system_generated/logs/transcript_full.jsonl",
          "workspacePaths": ["/home/dev/demo-project"]
        }
        """;

    private ConfigStore Config(string json)
    {
        var path = Path.Combine(_dir, $"config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        return new ConfigStore(path);
    }

    // ---------------------------------------------------------------- payload translation & card fields

    [Fact]
    public void CapturedRunCommandBecomesABashRequestInTheWorkspaceFolder()
    {
        var r = AntigravityHook.ToPermissionRequest(Json(CapturedRunCommand))!.Value;
        Assert.Equal("Bash", r.GetProperty("tool_name").GetString());
        Assert.Equal("npm test", r.GetProperty("tool_input").GetProperty("command").GetString());
        Assert.Equal("/home/dev/demo-project", r.GetProperty("cwd").GetString());
        Assert.Equal("11111111-2222-3333-4444-555555555555", r.GetProperty("session_id").GetString());
    }

    [Fact]
    public void EmptyCwdFallsBackToFirstWorkspacePath()
    {
        var r = AntigravityHook.ToPermissionRequest(Json("""
            {"hookEventName":"PreToolUse","cwd":"","workspacePaths":["/home/dev/fallback-app"],
             "conversationId":"c1","toolCall":{"name":"run_command","args":{"CommandLine":"git status"}}}
            """))!.Value;
        Assert.Equal("/home/dev/fallback-app", r.GetProperty("cwd").GetString());
    }

    [Fact]
    public void WriteFileAndEditFileMapToWriteAndEditCards()
    {
        var writeReq = AntigravityHook.ToPermissionRequest(Json("""
            {"hookEventName":"PreToolUse","cwd":"/home/dev/app","conversationId":"c1",
             "toolCall":{"name":"write_file","args":{"Path":"/home/dev/app/hello.txt","Content":"hello world"}}}
            """))!.Value;
        Assert.Equal("Write", writeReq.GetProperty("tool_name").GetString());
        Assert.Equal("/home/dev/app/hello.txt", writeReq.GetProperty("tool_input").GetProperty("file_path").GetString());
        Assert.Equal("hello world", writeReq.GetProperty("tool_input").GetProperty("content").GetString());

        var editReq = AntigravityHook.ToPermissionRequest(Json("""
            {"hookEventName":"PreToolUse","cwd":"/home/dev/app","conversationId":"c1",
             "toolCall":{"name":"edit_file","args":{"Path":"/home/dev/app/a.cs","Target":"old","Replacement":"new"}}}
            """))!.Value;
        Assert.Equal("Edit", editReq.GetProperty("tool_name").GetString());
        Assert.Equal("/home/dev/app/a.cs", editReq.GetProperty("tool_input").GetProperty("file_path").GetString());
        Assert.Equal("new", editReq.GetProperty("tool_input").GetProperty("new_string").GetString());

        var multiEditReq = AntigravityHook.ToPermissionRequest(Json("""
            {"hookEventName":"PreToolUse","cwd":"/home/dev/app","conversationId":"c1",
             "toolCall":{"name":"edit_file","args":{"Path":"/home/dev/app/b.cs","Edits":[{"Target":"a","Replacement":"b"}]}}}
            """))!.Value;
        Assert.Equal("Edit", multiEditReq.GetProperty("tool_name").GetString());
        Assert.Equal("b", multiEditReq.GetProperty("tool_input").GetProperty("edits")[0].GetProperty("new_string").GetString());
    }

    [Fact]
    public void CallMcpToolAndOtherMatchedToolsPreserveServerToolAndArgs()
    {
        var mcp = AntigravityHook.ToPermissionRequest(Json("""
            {"hookEventName":"PreToolUse","cwd":"/home/dev/app","conversationId":"c1",
             "toolCall":{"name":"call_mcp_tool","args":{"ServerName":"github","ToolName":"create_issue","Arguments":{"title":"Bug"}}}}
            """))!.Value;
        Assert.Equal("mcp__github__create_issue", mcp.GetProperty("tool_name").GetString());
        Assert.Equal("Bug", mcp.GetProperty("tool_input").GetProperty("title").GetString());

        var eager = AntigravityHook.ToPermissionRequest(Json("""
            {"hookEventName":"PreToolUse","cwd":"/home/dev/app","conversationId":"c1",
             "toolCall":{"name":"mcp_github_list_issues","args":{"repo":"phonebox"}}}
            """))!.Value;
        Assert.Equal("mcp_github_list_issues", eager.GetProperty("tool_name").GetString());
        Assert.Equal("phonebox", eager.GetProperty("tool_input").GetProperty("repo").GetString());
    }

    [Theory]
    [InlineData("""{"hookEventName":"PostToolUse","toolCall":{"name":"run_command","args":{"CommandLine":"ls"}}}""")]
    [InlineData("""{"hookEventName":"PreToolUse","toolCall":{"name":"","args":{}}}""")]
    [InlineData("""{"hookEventName":"PreToolUse","toolCall":{"name":"run_command","args":{"CommandLine":""}}}""")]
    [InlineData("""{"hookEventName":"PreToolUse","toolCall":{"name":"write_file","args":{"Path":""}}}""")]
    [InlineData("""{"hookEventName":"PreToolUse","toolCall":{"name":"edit_file","args":{}}}""")]
    [InlineData("""{"hookEventName":"PreToolUse"}""")]
    [InlineData("""[1,2,3]""")]
    public void UnknownEventsAndIncompleteShapesFailOpen(string input) =>
        Assert.Null(AntigravityHook.ToPermissionRequest(Json(input)));

    // ---------------------------------------------------------------- decisions & fail-open paths

    [Fact]
    public void DecisionsUseAntigravityDecisionField()
    {
        Assert.Equal("""{"decision":"auto_approve"}""", JsonSerializer.Serialize(AntigravityHook.Output("allow")));
        Assert.Equal("""{"decision":"auto_approve"}""", JsonSerializer.Serialize(AntigravityHook.Output("always")));
        var denied = JsonSerializer.Serialize(AntigravityHook.Output("deny"));
        Assert.Contains("\"decision\":\"deny\"", denied);
        Assert.Contains("\"reason\":", denied);
        Assert.Null(AntigravityHook.Output(null));
        Assert.Null(AntigravityHook.Output("skip"));
    }

    [Fact]
    public async Task CardShowsToolCommandAndProjectWithoutPromptOrTranscript()
    {
        var cfg = Config("""{"claude":{"phoneApprovals":false,"timeoutSec":30},"antigravity":{"phoneApprovals":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var pending = AntigravityHook.HandleAsync(Json(CapturedRunCommand), cfg, approvals, sessions, CancellationToken.None);
        var card = Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity");
        Assert.Equal("demo-project", card.Project);
        Assert.Equal("Run a command", card.Tool);
        Assert.Equal("npm test", card.Detail);
        Assert.False(card.Always);
        // Never leak user prompt or transcript path onto the card.
        var cardJson = JsonSerializer.Serialize(card);
        Assert.DoesNotContain("secret prompt text", cardJson);
        Assert.DoesNotContain("transcript_full.jsonl", cardJson);

        Assert.True(approvals.Decide(card.Id, "allow"));
        Assert.Equal("""{"decision":"auto_approve"}""", JsonSerializer.Serialize(await pending));
    }

    [Fact]
    public async Task DenyFromPhoneReturnsDenyDecisionWithReason()
    {
        var cfg = Config("""{"claude":{"timeoutSec":30},"antigravity":{"phoneApprovals":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var pending = AntigravityHook.HandleAsync(Json(CapturedRunCommand), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), CancellationToken.None);
        var card = Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity");
        Assert.True(approvals.Decide(card.Id, "deny"));
        var reply = JsonSerializer.Serialize(await pending);
        Assert.Contains("\"decision\":\"deny\"", reply);
        Assert.Contains("Denied from the PhoneBox panel.", reply);
    }

    [Fact]
    public async Task SwitchOffFailsOpenWithoutShowingACard()
    {
        var cfg = Config("""{"claude":{"phoneApprovals":true,"timeoutSec":30},"antigravity":{"phoneApprovals":false}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var result = await AntigravityHook.HandleAsync(Json(CapturedRunCommand), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), CancellationToken.None);
        Assert.Null(result);
        Assert.Empty(approvals.Snapshot());
    }

    [Fact]
    public async Task NoPhoneConnectedFailsOpen()
    {
        var cfg = Config("""{"claude":{"timeoutSec":30},"antigravity":{"phoneApprovals":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, 0);

        var result = await AntigravityHook.HandleAsync(Json(CapturedRunCommand), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), CancellationToken.None);
        Assert.Null(result);
    }

    [Fact]
    public async Task CancelledRequestFailsOpen()
    {
        var cfg = Config("""{"claude":{"timeoutSec":30},"antigravity":{"phoneApprovals":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        using var cts = new CancellationTokenSource();
        var pending = AntigravityHook.HandleAsync(Json(CapturedRunCommand), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), cts.Token);
        Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity");
        cts.Cancel();
        Assert.Null(await pending);
    }

    // ---------------------------------------------------------------- hooks.json install / merge / backup / remove

    [Fact]
    public void InstallCreatesHooksFileAndRemoveCleansItUp()
    {
        var path = Path.Combine(_dir, ".gemini", "config", "hooks.json");
        Assert.False(AntigravityHook.Installed(path));

        Assert.Null(AntigravityHook.Configure(true, 8765, 90, path, windows: false));
        Assert.True(AntigravityHook.Installed(path));
        Assert.False(File.Exists(path + ".phonebox.bak")); // nothing existed to back up

        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var entry = root[AntigravityHook.HookKey]!.AsObject();
        var group = entry["PreToolUse"]![0]!.AsObject();
        Assert.Equal(AntigravityHook.DefaultMatcher, group["matcher"]!.GetValue<string>());
        var handler = group["hooks"]![0]!.AsObject();
        Assert.Equal("command", handler["type"]!.GetValue<string>());
        Assert.Contains("http://127.0.0.1:8765/api/hooks/antigravity/permission", handler["command"]!.GetValue<string>());
        Assert.Equal(105, handler["timeout"]!.GetValue<int>());

        Assert.Null(AntigravityHook.Configure(false, 8765, 90, path, windows: false));
        Assert.False(AntigravityHook.Installed(path));
        Assert.True(File.Exists(path + ".phonebox.bak"));
    }

    [Fact]
    public void InstallMergesWithExistingHooksWritesBackupAndRemovePreservesOtherHooks()
    {
        var path = Path.Combine(_dir, "hooks.json");
        const string original = """
            {
              "herdr": {
                "PreInvocation": [
                  {
                    "type": "command",
                    "command": "bash '/home/dev/.gemini/config/hooks/herdr.sh' session",
                    "timeout": 10
                  }
                ]
              }
            }
            """;
        File.WriteAllText(path, original);

        Assert.Null(AntigravityHook.Configure(true, 9123, 60, path, windows: false));
        Assert.True(AntigravityHook.Installed(path));
        Assert.Equal(original, File.ReadAllText(path + ".phonebox.bak"));

        var merged = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.NotNull(merged["herdr"]);
        Assert.NotNull(merged[AntigravityHook.HookKey]);

        // Reinstall on a new port replaces the entry rather than duplicating it.
        Assert.Null(AntigravityHook.Configure(true, 9999, 120, path, windows: true));
        var updated = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Equal(2, updated.Count);
        var cmd = updated[AntigravityHook.HookKey]!["PreToolUse"]![0]!["hooks"]![0]!["command"]!.GetValue<string>();
        Assert.Contains("curl.exe", cmd);
        Assert.Contains("127.0.0.1:9999/api/hooks/antigravity/permission", cmd);
        Assert.Contains("|| exit /b 0", cmd);

        // Removing takes out only phonebox-approvals and leaves herdr intact.
        Assert.Null(AntigravityHook.Configure(false, 9999, 120, path, windows: true));
        Assert.False(AntigravityHook.Installed(path));
        var afterRemove = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.NotNull(afterRemove["herdr"]);
        Assert.Null(afterRemove[AntigravityHook.HookKey]);
    }

    [Fact]
    public void BrokenHooksFileReturnsErrorAndIsLeftUntouched()
    {
        var path = Path.Combine(_dir, "hooks.json");
        const string broken = "{ not valid json";
        File.WriteAllText(path, broken);

        var err = AntigravityHook.Configure(true, 8765, 90, path, windows: false);
        Assert.NotNull(err);
        Assert.Equal(broken, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".phonebox.bak"));
    }

    [Fact]
    public void RemoveWithoutOurHookLeavesExistingFileUntouched()
    {
        var path = Path.Combine(_dir, "hooks.json");
        const string original = """{"other":{"Stop":[{"type":"command","command":"echo hi"}]}}""";
        File.WriteAllText(path, original);

        Assert.Null(AntigravityHook.Configure(false, 8765, 90, path, windows: false));
        Assert.Equal(original, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".phonebox.bak"));
    }

    [Fact]
    public void InstallWritesPreToolUsePostToolUseAndDirectStopArrayAndCleansAll()
    {
        var path = Path.Combine(_dir, "hooks-all.json");
        const string original = """
            {
              "other": {
                "Stop": [{"type": "command", "command": "echo other"}]
              }
            }
            """;
        File.WriteAllText(path, original);

        Assert.Null(AntigravityHook.Configure(true, 8765, 90, path, windows: false));
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var ours = root[AntigravityHook.HookKey]!.AsObject();

        // PreToolUse matcher group
        var preGroup = ours["PreToolUse"]![0]!.AsObject();
        Assert.Equal(AntigravityHook.DefaultMatcher, preGroup["matcher"]!.GetValue<string>());
        Assert.Contains("/api/hooks/antigravity/permission", preGroup["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal(105, preGroup["hooks"]![0]!["timeout"]!.GetValue<int>());

        // PostToolUse matcher group
        var postGroup = ours["PostToolUse"]![0]!.AsObject();
        Assert.Equal(AntigravityHook.DefaultMatcher, postGroup["matcher"]!.GetValue<string>());
        Assert.Contains("/api/hooks/antigravity/continued", postGroup["hooks"]![0]!["command"]!.GetValue<string>());
        Assert.Equal(10, postGroup["hooks"]![0]!["timeout"]!.GetValue<int>());

        // Stop is a direct handler array (no matcher wrapper)
        var stopHandler = ours["Stop"]![0]!.AsObject();
        Assert.Null(stopHandler["matcher"]);
        Assert.Null(stopHandler["hooks"]);
        Assert.Equal("command", stopHandler["type"]!.GetValue<string>());
        Assert.Contains("/api/hooks/antigravity/stop", stopHandler["command"]!.GetValue<string>());
        Assert.Equal(105, stopHandler["timeout"]!.GetValue<int>());

        // Add a stray Stop handler under another key pointing to our StopEndpoint; Configure(false) should clean both.
        root["other"]!["Stop"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "command",
            ["command"] = "curl -s http://127.0.0.1:8765/api/hooks/antigravity/stop",
        });
        File.WriteAllText(path, root.ToJsonString());

        Assert.Null(AntigravityHook.Configure(false, 8765, 90, path, windows: false));
        Assert.False(AntigravityHook.Installed(path));
        var after = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.Null(after[AntigravityHook.HookKey]);
        Assert.Single(after["other"]!["Stop"]!.AsArray());
        Assert.Equal("echo other", after["other"]!["Stop"]![0]!["command"]!.GetValue<string>());
    }

    [Fact]
    public void InstalledDetectsDirectStopOrContinuedHandlerUnderCustomKey()
    {
        var path = Path.Combine(_dir, "hooks-custom.json");
        File.WriteAllText(path, """{"custom":{"Stop":[{"type":"command","command":"curl http://127.0.0.1:8765/api/hooks/antigravity/stop"}]}}""");
        Assert.True(AntigravityHook.Installed(path));
        Assert.Null(AntigravityHook.Configure(false, 8765, 90, path, windows: false));
        Assert.False(AntigravityHook.Installed(path));
        Assert.Empty(JsonNode.Parse(File.ReadAllText(path))!.AsObject());

        File.WriteAllText(path, """{"custom":{"PostToolUse":[{"matcher":".*","hooks":[{"type":"command","command":"curl http://127.0.0.1:8765/api/hooks/antigravity/continued"}]}]}}""");
        Assert.True(AntigravityHook.Installed(path));
    }

    // ---------------------------------------------------------------- Reply-on-Stop & PostToolUse withdrawal

    private const string CapturedStop = """
        {
          "hookEventName": "Stop",
          "conversationId": "stop-conv-0001",
          "cwd": "/home/dev/demo-project",
          "fullyIdle": true,
          "terminationReason": "NO_TOOL_CALL"
        }
        """;

    private string WriteStopTranscript(string convId, string reply)
    {
        var path = Path.Combine(_dir, ".gemini", "antigravity", "brain", convId, ".system_generated", "logs", "transcript.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new { type = "PLANNER_RESPONSE", content = reply }) + "\n");
        return path;
    }

    [Fact]
    public async Task StopHookContinueReturnsDecisionAndReason()
    {
        var cfg = Config("""{"claude":{"timeoutSec":30,"onlyWhenAway":false},"antigravity":{"replyOnStop":true,"shareConversation":false}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        WriteStopTranscript("stop-conv-0001", "SECRET REPLY MUST NOT SHOW");

        var pending = AntigravityHook.HandleStopAsync(Json(CapturedStop), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), CancellationToken.None, _dir);
        var card = Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity");
        Assert.Equal("demo-project", card.Project);
        Assert.Equal(AntigravityHook.ReplyTitle, card.Tool);
        Assert.Equal("question", card.Kind);
        Assert.True(card.Custom);
        Assert.True(card.Reply);
        Assert.DoesNotContain("SECRET REPLY", card.Detail);
        Assert.Contains("Antigravity finished its turn", card.Detail);

        Assert.True(approvals.Decide(card.Id, "answer", "Run the linter next"));
        Assert.Equal("""{"decision":"continue","reason":"Run the linter next"}""", JsonSerializer.Serialize(await pending));
    }

    [Fact]
    public async Task StopHookIncludesLastReplyWhenShareConversationIsOn()
    {
        var cfg = Config("""{"claude":{"timeoutSec":30,"onlyWhenAway":false},"antigravity":{"replyOnStop":true,"shareConversation":true,"shareSessionTitles":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance, cfg)
        {
            Sessions = [new AgentSession("antigravity:stop-conv-0001", "antigravity", "antigravity-stop", "MyProj", "idle", null, 0, 0, Title: "Fix tests")],
        };
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        WriteStopTranscript("stop-conv-0001", "All unit tests pass.");

        var pending = AntigravityHook.HandleStopAsync(Json(CapturedStop), cfg, approvals, sessions, CancellationToken.None, _dir);
        var card = Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity");
        Assert.Equal("Fix tests", card.Project);
        Assert.Equal("MyProj", card.UntitledProject);
        Assert.Equal("All unit tests pass.", card.Detail);

        // /api/approvals/waiting must never leak a conversation-derived title even when cwd is empty or a drive root.
        var waitingJson = JsonSerializer.Serialize(ApprovalApi.Waiting([card with { Cwd = "" }]));
        Assert.DoesNotContain("Fix tests", waitingJson);
        Assert.Contains("MyProj", waitingJson);
        var noUntitledJson = JsonSerializer.Serialize(ApprovalApi.Waiting([card with { Cwd = "C:\\", UntitledProject = null }]));
        Assert.DoesNotContain("Fix tests", noUntitledJson);

        Assert.True(approvals.Decide(card.Id, "skip"));
        Assert.Null(await pending);
    }

    [Fact]
    public async Task StopHookWithdrawsStaleNonReplyCardsBeforeAsking()
    {
        var cfg = Config("""{"claude":{"timeoutSec":30,"onlyWhenAway":false},"antigravity":{"replyOnStop":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var stale = new Approval("stale-1", "Antigravity", "stop-conv-0001", "demo-project", "/home/dev/demo-project",
            "Run a command", "ls", null, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30_000, "permission");
        var staleTask = approvals.AskAsync(stale, CancellationToken.None);

        using var cts = new CancellationTokenSource();
        var stopTask = AntigravityHook.HandleStopAsync(Json(CapturedStop), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), cts.Token, _dir);
        Assert.Null(await staleTask);
        Assert.Equal(AntigravityHook.ReplyTitle, Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity").Tool);
        cts.Cancel();
        Assert.Null(await stopTask);
    }

    [Theory]
    [InlineData("""{"hookEventName":"Stop","conversationId":"c1","fullyIdle":false,"terminationReason":"NO_TOOL_CALL"}""")]
    [InlineData("""{"hookEventName":"Stop","conversationId":"c1","terminationReason":"NO_TOOL_CALL"}""")]
    [InlineData("""{"hookEventName":"Stop","conversationId":"c1","fullyIdle":true,"terminationReason":"CANCELLED"}""")]
    [InlineData("""{"hookEventName":"Stop","conversationId":"","fullyIdle":true,"terminationReason":"NO_TOOL_CALL"}""")]
    [InlineData("""{"hookEventName":"PreToolUse","conversationId":"c1","fullyIdle":true,"terminationReason":"NO_TOOL_CALL"}""")]
    public async Task StopHookFailsOpenOnInvalidOrBusyPayload(string payload)
    {
        var cfg = Config("""{"claude":{"timeoutSec":30,"onlyWhenAway":false},"antigravity":{"replyOnStop":true}}""");
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        Assert.Null(await AntigravityHook.HandleStopAsync(Json(payload), cfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), CancellationToken.None, _dir));
        Assert.Empty(approvals.Snapshot());
    }

    [Fact]
    public async Task StopHookOffAndCancelledReturnNull()
    {
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var offCfg = Config("""{"claude":{"timeoutSec":30,"onlyWhenAway":false},"antigravity":{"replyOnStop":false}}""");
        Assert.Null(await AntigravityHook.HandleStopAsync(Json(CapturedStop), offCfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), CancellationToken.None, _dir));
        Assert.Empty(approvals.Snapshot());

        var onCfg = Config("""{"claude":{"timeoutSec":30,"onlyWhenAway":false},"antigravity":{"replyOnStop":true}}""");
        using var cts = new CancellationTokenSource();
        var pending = AntigravityHook.HandleStopAsync(Json(CapturedStop), onCfg, approvals, new SessionMonitor(NullLogger<SessionMonitor>.Instance), cts.Token, _dir);
        Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity");
        cts.Cancel();
        Assert.Null(await pending);
    }

    [Fact]
    public async Task ContinuedOnPostToolUseWithdrawsPermissionsButKeepsReplyCard()
    {
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var exp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30_000;

        var permTask = approvals.AskAsync(new Approval("perm-1", "Antigravity", "conv-1", "proj", "/proj", "Run a command", "ls", null, 0, exp, "permission"), CancellationToken.None);
        var replyTask = approvals.AskAsync(new Approval("reply-1", "Antigravity", "conv-1", "proj", "/proj", AntigravityHook.ReplyTitle, "Finished", null, 0, exp, "question", Custom: true, Reply: true), CancellationToken.None);

        // Non-PostToolUse ignored.
        Assert.Equal(0, AntigravityHook.Continued(Json("""{"hookEventName":"PreToolUse","conversationId":"conv-1"}"""), approvals));
        Assert.Equal(2, approvals.Snapshot().Count);

        // PostToolUse withdraws permission card only, keeps reply card.
        Assert.Equal(1, AntigravityHook.Continued(Json("""{"hookEventName":"PostToolUse","conversationId":"conv-1"}"""), approvals));
        Assert.Null(await permTask);
        var remaining = Assert.Single(approvals.Snapshot());
        Assert.Equal("reply-1", remaining.Id);

        Assert.True(approvals.Decide("reply-1", "skip"));
        Assert.Null(await replyTask);
    }
}
