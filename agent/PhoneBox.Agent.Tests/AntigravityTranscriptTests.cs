using System.Text;
using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

[Collection("AntigravityTranscript cache")]
public sealed class AntigravityTranscriptTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("phonebox-agy-transcript-").FullName;

    public void Dispose()
    {
        AntigravityTranscript.Trim([], false);
        try { Directory.Delete(_home, true); } catch { }
    }

    private string WriteTranscript(string convId, IEnumerable<string> lines, bool cli = false, DateTime? writeTimeUtc = null, bool bom = false)
    {
        var root = cli ? "antigravity-cli" : "antigravity";
        var path = Path.Combine(_home, ".gemini", root, "brain", convId, ".system_generated", "logs", "transcript.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", lines) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: bom));
        if (writeTimeUtc is { } t) File.SetLastWriteTimeUtc(path, t);
        return path;
    }

    private static AgentSession Session(string convId, string tool = "antigravity") =>
        new($"{tool}:{convId}", tool, $"antigravity-{convId[..4]}", "Antigravity", "idle", null, 0, 0);

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    // ---------------------------------------------------------------- FindFile & validation

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("../escape1")]
    [InlineData("foo/bar123")]
    [InlineData(@"foo\bar123")]
    [InlineData("has space 1")]
    [InlineData("has.dot.12")]
    public void FindFileRejectsInvalidAndTraversalIds(string badId)
    {
        Assert.Null(AntigravityTranscript.FindFile(badId, _home));
        Assert.Null(AntigravityTranscript.ReadLastAssistantMessage(badId, _home));
    }

    [Fact]
    public void FindFileFindsAppAndCliAndPrefersNewer()
    {
        const string appOnly = "conv-app-0001";
        const string cliOnly = "conv-cli-0001";
        const string both = "conv-both-001";

        var appPath = WriteTranscript(appOnly, ["""{"type":"USER_INPUT","content":"hi"}"""], cli: false);
        var cliPath = WriteTranscript(cliOnly, ["""{"type":"USER_INPUT","content":"hi"}"""], cli: true);
        Assert.Equal(appPath, AntigravityTranscript.FindFile(appOnly, _home));
        Assert.Equal(cliPath, AntigravityTranscript.FindFile(cliOnly, _home));

        var oldTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newTime = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        var bothApp = WriteTranscript(both, ["""{"type":"USER_INPUT","content":"app"}"""], cli: false, writeTimeUtc: oldTime);
        var bothCli = WriteTranscript(both, ["""{"type":"USER_INPUT","content":"cli"}"""], cli: true, writeTimeUtc: newTime);
        Assert.Equal(bothCli, AntigravityTranscript.FindFile(both, _home));

        File.SetLastWriteTimeUtc(bothApp, newTime.AddMinutes(5));
        Assert.Equal(bothApp, AntigravityTranscript.FindFile(both, _home));
    }

    // ---------------------------------------------------------------- Parsing & privacy

    [Fact]
    public void ParseReadsMessagesAndStepsWithoutLeakingThinking()
    {
        var lines = new[]
        {
            "",
            "{ not json",
            """{"type":"SYSTEM_MESSAGE","content":"hidden system prompt","created_at":"2026-05-01T10:00:00Z"}""",
            """{"type":"USER_INPUT","content":"  Fix the bug  ","created_at":"2026-05-01T10:00:01Z"}""",
            """{"type":"PLANNER_RESPONSE","thinking":"SUPER SECRET THINKING","content":"Checking files.","status":"RUNNING","created_at":"2026-05-01T10:00:02Z","tool_calls":[{"name":"read_file","args":{"Path":"\"C:\\\\Dev\\\\phonebox\\\\Config.cs\""}},{"name":"run_command","args":{"CommandLine":"\"\\\"C:\\\\Program Files\\\\dotnet\\\\dotnet.exe\\\" test --filter Foo\""}},{"name":"call_mcp_tool","args":{"ServerName":"\"github\"","ToolName":"\"list_issues\"","Arguments":"{\"state\":\"open\"}"}},{"name":"search_web","args":{"query":"secret query"}}]}""",
            """{"type":"GENERIC","content":"tool output secret","created_at":"2026-05-01T10:00:03Z"}""",
            """{"type":"PLANNER_RESPONSE","thinking":"MORE SECRET THOUGHTS","status":"RUNNING","created_at":"2026-05-01T10:00:04Z","tool_calls":[{"name":"edit_file","args":{"Path":"/home/dev/repo/Program.cs","Target":"old secret","Replacement":"new secret"}}]}""",
            """{"type":"ERROR_MESSAGE","content":"ignored error","created_at":"2026-05-01T10:00:05Z"}""",
            """{"type":"PLANNER_RESPONSE","thinking":"FINAL SECRET","content":"All done.","created_at":"2026-05-01T10:00:06Z"}""",
        };

        var view = AntigravityTranscript.Parse(lines);

        Assert.Equal(3, view.Messages.Count);
        Assert.Equal("user", view.Messages[0].Role);
        Assert.Equal("Fix the bug", view.Messages[0].Text);
        Assert.Equal(DateTimeOffset.Parse("2026-05-01T10:00:01Z").ToUnixTimeMilliseconds(), view.Messages[0].At);
        Assert.Equal("assistant", view.Messages[1].Role);
        Assert.Equal("Checking files.", view.Messages[1].Text);
        Assert.Equal("assistant", view.Messages[2].Role);
        Assert.Equal("All done.", view.Messages[2].Text);

        Assert.Equal(5, view.Steps.Count);
        Assert.Equal(("read_file", "Config.cs", false), (view.Steps[0].Tool, view.Steps[0].Detail, view.Steps[0].Running));
        Assert.Equal(("run_command", "dotnet.exe", false), (view.Steps[1].Tool, view.Steps[1].Detail, view.Steps[1].Running));
        Assert.Equal(("call_mcp_tool", "github / list_issues", false), (view.Steps[2].Tool, view.Steps[2].Detail, view.Steps[2].Running));
        Assert.Equal(("search_web", null, false), (view.Steps[3].Tool, view.Steps[3].Detail, view.Steps[3].Running));
        Assert.Equal(("edit_file", "Program.cs", false), (view.Steps[4].Tool, view.Steps[4].Detail, view.Steps[4].Running));

        var serialized = JsonSerializer.Serialize(view);
        Assert.DoesNotContain("SECRET", serialized);
        Assert.DoesNotContain("hidden system", serialized);
        Assert.DoesNotContain("tool output secret", serialized);
        Assert.DoesNotContain("--filter", serialized);
        Assert.DoesNotContain("Program Files", serialized);
        Assert.DoesNotContain("old secret", serialized);
        Assert.DoesNotContain("secret query", serialized);
    }

    [Fact]
    public void FirstCommandTokenSkipsEnvAssignmentsAndRejectsUnterminatedQuotes()
    {
        Assert.Equal("npm", AntigravityTranscript.FirstCommandToken("API_KEY=sk-12345 NODE_ENV=test npm test"));
        Assert.Equal("git.exe", AntigravityTranscript.FirstCommandToken("FOO=bar \"C:\\Program Files\\Git\\bin\\git.exe\" status"));
        Assert.Null(AntigravityTranscript.FirstCommandToken("API_KEY=sk-12345"));
        Assert.Null(AntigravityTranscript.FirstCommandToken("\"C:\\dir\\secret arg"));
        Assert.Null(AntigravityTranscript.FindFile("valid-id-1\n", _home));
    }

    [Fact]
    public void RunningStepStaysRunningUntilNextEvent()
    {
        var runningOnly = AntigravityTranscript.Parse([
            """{"type":"PLANNER_RESPONSE","status":"RUNNING","created_at":"2026-05-01T10:00:00Z","tool_calls":[{"name":"run_command","args":{"CommandLine":"npm test"}}]}""",
        ]);
        Assert.True(Assert.Single(runningOnly.Steps).Running);
        Assert.Equal("npm", runningOnly.Steps[0].Detail);

        var followedByGeneric = AntigravityTranscript.Parse([
            """{"type":"PLANNER_RESPONSE","status":"RUNNING","tool_calls":[{"name":"run_command","args":{"CommandLine":"npm test"}}]}""",
            """{"type":"GENERIC","content":"done"}""",
        ]);
        Assert.False(Assert.Single(followedByGeneric.Steps).Running);

        var followedByPlanner = AntigravityTranscript.Parse([
            """{"type":"PLANNER_RESPONSE","status":"RUNNING","tool_calls":[{"name":"run_command","args":{"CommandLine":"npm test"}}]}""",
            """{"type":"PLANNER_RESPONSE","content":"ok"}""",
        ]);
        Assert.False(Assert.Single(followedByPlanner.Steps).Running);
    }

    [Fact]
    public void ParseSanitizesControlAndFormatCharsAndCapsLength()
    {
        var longName = "ab\u0007cd\u200B" + new string('a', 120);
        var view = AntigravityTranscript.Parse([
            JsonSerializer.Serialize(new
            {
                type = "PLANNER_RESPONSE",
                tool_calls = new object[]
                {
                    new { name = longName, args = new { } },
                    new { name = "write_file", args = new { Path = "/tmp/dir/he\u0000llo\u200E.cs" } },
                },
            }),
        ]);

        Assert.Equal(2, view.Steps.Count);
        Assert.Equal(81, view.Steps[0].Tool.Length); // 80 chars + '…'
        Assert.StartsWith("abcd", view.Steps[0].Tool, StringComparison.Ordinal);
        Assert.DoesNotContain("\u0007", view.Steps[0].Tool, StringComparison.Ordinal);
        Assert.DoesNotContain("\u200B", view.Steps[0].Tool, StringComparison.Ordinal);
        Assert.Equal("hello.cs", view.Steps[1].Detail);
    }

    [Theory]
    [InlineData("git status --short", "git")]
    [InlineData("'/usr/bin/git' log -n 1", "git")]
    [InlineData("\"C:\\Program Files\\nodejs\\node.exe\" app.js", "node.exe")]
    [InlineData("cd /secret/path && ls", "cd")]
    [InlineData("git;rm -rf /", "git")]
    [InlineData("   ", null)]
    public void FirstCommandTokenStripsPathQuotesAndArguments(string cmd, string? expected) =>
        Assert.Equal(expected, AntigravityTranscript.FirstCommandToken(cmd));

    [Fact]
    public void UnwrapArgHandlesPlainAndJsonEncodedStrings()
    {
        Assert.Equal(@"c:\Dev\foo.cs", AntigravityTranscript.UnwrapArg(Json("""{"Path":"\"c:\\\\Dev\\\\foo.cs\""}"""), "Path"));
        Assert.Equal("/home/dev/foo.cs", AntigravityTranscript.UnwrapArg(Json("""{"Path":"/home/dev/foo.cs"}"""), "Path"));
        Assert.Equal("\"unterminated", AntigravityTranscript.UnwrapArg(Json("""{"Path":"\"unterminated"}"""), "Path"));
        Assert.Null(AntigravityTranscript.UnwrapArg(Json("""{"Path":123}"""), "Path"));
    }

    [Fact]
    public void DetailForMcpRequiresBothServerAndTool()
    {
        Assert.Equal("srv / op", AntigravityTranscript.Detail("call_mcp_tool", Json("""{"ServerName":"srv","ToolName":"op"}""")));
        Assert.Null(AntigravityTranscript.Detail("call_mcp_tool", Json("""{"ServerName":"srv"}""")));
        Assert.Null(AntigravityTranscript.Detail("call_mcp_tool", Json("""{"ToolName":"op"}""")));
    }

    [Fact]
    public void ParseCapsMessagesAndStepsToLatest()
    {
        var lines = new List<string>();
        for (var i = 0; i < 40; i++)
            lines.Add(JsonSerializer.Serialize(new { type = "USER_INPUT", content = $"msg-{i}" }));
        for (var i = 0; i < 20; i++)
            lines.Add(JsonSerializer.Serialize(new { type = "PLANNER_RESPONSE", tool_calls = new[] { new { name = $"tool_{i}", args = new { } } } }));

        var view = AntigravityTranscript.Parse(lines);
        Assert.Equal(AntigravityTranscript.MaxMessages, view.Messages.Count);
        Assert.Equal("msg-10", view.Messages[0].Text);
        Assert.Equal("msg-39", view.Messages[^1].Text);
        Assert.Equal(AntigravityTranscript.MaxSteps, view.Steps.Count);
        Assert.Equal("tool_8", view.Steps[0].Tool);
        Assert.Equal("tool_19", view.Steps[^1].Tool);
    }

    [Fact]
    public void TrimAndCapDoesNotSplitSurrogatePairs()
    {
        // 'a' (1) + 'b' (1) + 😀 (2 UTF-16 code units) => length 4; cap at 3 would land on high surrogate of 😀.
        var capped = AntigravityTranscript.TrimAndCap("  ab😀cd  ", 3);
        Assert.Equal("ab…", capped);
        Assert.False(char.IsHighSurrogate(capped[^2]));

        Assert.Equal("ab😀…", AntigravityTranscript.TrimAndCap("ab😀cd", 4));
        Assert.Equal("short", AntigravityTranscript.TrimAndCap("  short  ", 10));
    }

    // ---------------------------------------------------------------- Read, BOM, TailBytes, Cache & Trim

    [Fact]
    public void ReadHandlesBomAndCachesByConvIdNotFilename()
    {
        const string conv1 = "conv-cache-01";
        const string conv2 = "conv-cache-02";
        var p1 = WriteTranscript(conv1, ["""{"type":"USER_INPUT","content":"first"}"""], bom: true);
        var p2 = WriteTranscript(conv2, ["""{"type":"USER_INPUT","content":"second"}"""], bom: false);

        var v1 = AntigravityTranscript.Read(p1);
        Assert.Equal("first", Assert.Single(v1.Messages).Text);
        AntigravityTranscript.Read(p2);
        Assert.True(AntigravityTranscript.IsCached(p1));
        Assert.True(AntigravityTranscript.IsCached(p2));

        // Trim keeps only conv1 using the brain/<convId> parent folder, not "transcript".
        AntigravityTranscript.Trim([conv1], enabled: true);
        Assert.True(AntigravityTranscript.IsCached(p1));
        Assert.False(AntigravityTranscript.IsCached(p2));

        // Idle timeout evicts conv1.
        AntigravityTranscript.Trim([conv1], enabled: true, now: DateTime.UtcNow.AddSeconds(AntigravityTranscript.CacheIdleSeconds + 5));
        Assert.False(AntigravityTranscript.IsCached(p1));

        // Disabled evicts everything.
        AntigravityTranscript.Read(p1);
        Assert.True(AntigravityTranscript.IsCached(p1));
        AntigravityTranscript.Trim([conv1], enabled: false);
        Assert.False(AntigravityTranscript.IsCached(p1));
    }

    [Fact]
    public void ReadRespectsMaxCachedFilesCap()
    {
        var paths = new List<string>();
        for (var i = 0; i < AntigravityTranscript.MaxCachedFiles + 3; i++)
        {
            var p = WriteTranscript($"conv-cap-{i:0000}", [$$"""{"type":"USER_INPUT","content":"m{{i}}"}"""]);
            AntigravityTranscript.Read(p);
            paths.Add(p);
        }

        Assert.True(paths.Count(AntigravityTranscript.IsCached) <= AntigravityTranscript.MaxCachedFiles);
        Assert.True(AntigravityTranscript.IsCached(paths[^1]));
    }

    [Fact]
    public void ReadSkipsPartialFirstLineAfterTailSeek()
    {
        const string convId = "conv-tail-001";
        var bigPadding = new string('x', 200_000);
        var lines = new List<string>();
        // Exceed 4 MB tail window.
        for (var i = 0; i < 24; i++)
            lines.Add(JsonSerializer.Serialize(new { type = "USER_INPUT", content = $"pad-{i}-{bigPadding}" }));
        lines.Add("""{"type":"PLANNER_RESPONSE","content":"final reply after seek"}""");
        var path = WriteTranscript(convId, lines);

        Assert.True(new FileInfo(path).Length > AntigravityTranscript.TailBytes);
        var view = AntigravityTranscript.Read(path);
        Assert.Equal("final reply after seek", view.Messages[^1].Text);
    }

    // ---------------------------------------------------------------- ForPhone & ReadLastAssistantMessage

    [Fact]
    public void ForPhoneRequiresEnabledAndLiveSession()
    {
        const string convId = "conv-phone-01";
        var path = WriteTranscript(convId, [
            """{"type":"USER_INPUT","content":"hello"}""",
            """{"type":"PLANNER_RESPONSE","content":"world"}""",
        ]);

        var off = JsonSerializer.SerializeToElement(AntigravityTranscript.ForPhone(false, [Session(convId)], $"antigravity:{convId}", _home));
        Assert.False(off.GetProperty("enabled").GetBoolean());
        Assert.False(off.TryGetProperty("messages", out _));
        Assert.False(AntigravityTranscript.IsCached(path));

        var notLive = JsonSerializer.SerializeToElement(AntigravityTranscript.ForPhone(true, [], $"antigravity:{convId}", _home));
        Assert.True(notLive.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, notLive.GetProperty("messages").GetArrayLength());

        var wrongPrefix = JsonSerializer.SerializeToElement(AntigravityTranscript.ForPhone(true, [Session(convId)], $"claude:{convId}", _home));
        Assert.True(wrongPrefix.GetProperty("enabled").GetBoolean());
        Assert.Equal(0, wrongPrefix.GetProperty("messages").GetArrayLength());

        var on = JsonSerializer.SerializeToElement(AntigravityTranscript.ForPhone(true, [Session(convId)], $"antigravity:{convId}", _home));
        Assert.True(on.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, on.GetProperty("messages").GetArrayLength());
        Assert.Equal("world", on.GetProperty("messages")[1].GetProperty("Text").GetString());
    }

    [Fact]
    public void ReadLastAssistantMessageCapsAtMaxReplyChars()
    {
        const string convId = "conv-reply-01";
        var longReply = new string('r', AntigravityTranscript.MaxReplyChars + 500);
        WriteTranscript(convId, [
            """{"type":"PLANNER_RESPONSE","content":"earlier"}""",
            JsonSerializer.Serialize(new { type = "PLANNER_RESPONSE", content = longReply }),
            """{"type":"USER_INPUT","content":"thanks"}""",
        ]);

        var last = AntigravityTranscript.ReadLastAssistantMessage(convId, _home);
        Assert.NotNull(last);
        Assert.Equal(AntigravityTranscript.MaxReplyChars + 1, last!.Length);
        Assert.EndsWith("…", last);

        const string noReply = "conv-noreply1";
        WriteTranscript(noReply, ["""{"type":"USER_INPUT","content":"only user"}"""]);
        Assert.Null(AntigravityTranscript.ReadLastAssistantMessage(noReply, _home));
    }
}
