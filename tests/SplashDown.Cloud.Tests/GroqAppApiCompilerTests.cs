using System.Text.Json;
using SplashDown.Cloud.Adapters;
using SplashDown.Core.Models;
using SplashDown.Screen;

namespace SplashDown.Cloud.Tests;

public class GroqAppApiCompilerTests
{
    private static readonly ProviderEndpoint GptOssEndpoint =
        new("groq", "openai/gpt-oss-120b", "https://api.groq.com/openai/v1");

    private static List<UIElement> Grounding()
    {
        return
        [
            new GroundedElement
            {
                Id = "btn-save",
                Name = "Save",
                ControlType = "Button",
                HelpText = "Save document",
                AcceleratorKey = "Ctrl+S",
                BoundingBox = new BoundingBox { X = 0, Y = 0, Width = 80, Height = 24 }
            },
            new GroundedElement
            {
                Id = "edit-note",
                Name = "Note",
                ControlType = "Edit",
                HelpText = "Note text",
                BoundingBox = new BoundingBox { X = 0, Y = 30, Width = 200, Height = 24 }
            },
            new UIElement
            {
                Id = "btn-find",
                Name = "Find",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 0, Y = 60, Width = 80, Height = 24 }
            }
        ];
    }

    private const string ActionsJson = """
        {"actions":[
          {"name":"Save All","kind":"hotkey","keys":"Ctrl+Shift+S","target_id":"","target_name":"","control_type":"","description":"Save all"},
          {"name":"quit_app","kind":"hotkey","keys":"alt+f4","target_id":"","target_name":"","control_type":"","description":"Quit"},
          {"name":"close_tab","kind":"hotkey","keys":"ctrl+w","target_id":"","target_name":"","control_type":"","description":"Close tab"},
          {"name":"bad_kind","kind":"shell","keys":"","target_id":"btn-save","target_name":"Save","control_type":"Button","description":"Bad"},
          {"name":"","kind":"hotkey","keys":"ctrl+s","target_id":"","target_name":"","control_type":"","description":"Blank name"},
          {"name":"click_mystery","kind":"uia_click","keys":"","target_id":"","target_name":"","control_type":"","description":"No target"},
          {"name":"click_save","kind":"uia_click","keys":"","target_id":"btn-save","target_name":"Save","control_type":"Button","description":"Click Save"},
          {"name":"type_note","kind":"uia_type","keys":"","target_id":"edit-note","target_name":"Note","control_type":"Edit","description":"Type a note"}
        ]}
        """;

    [Fact]
    public async Task CompileAsync_HitsGroqEndpoint_WithStrictSchemaAndFiltersUnsafeActions()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(ActionsJson));
        var runLog = new RecordingRunLog();
        var compiler = new GroqAppApiCompiler(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("super-secret-key-999"),
            runLog);

        var spec = await compiler.CompileAsync("notepad", Grounding(), CancellationToken.None);

        Assert.NotNull(spec);
        Assert.Equal("notepad", spec!.App);
        Assert.Equal(new[] { "save_all", "click_save", "type_note" }, spec.Actions.Select(a => a.Name));
        Assert.Equal("hotkey", spec.Actions[0].Kind);
        Assert.Equal("ctrl+shift+s", spec.Actions[0].Keys);
        Assert.Equal("uia_click", spec.Actions[1].Kind);
        Assert.Equal("btn-save", spec.Actions[1].TargetId);
        Assert.Equal("uia_type", spec.Actions[2].Kind);
        Assert.Equal("edit-note", spec.Actions[2].TargetId);

        var request = transport.LastRequest!;
        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", request.Endpoint.AbsoluteUri);
        Assert.Equal("Bearer super-secret-key-999", request.Headers["Authorization"]);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var root = document.RootElement;
        Assert.Equal("openai/gpt-oss-120b", root.GetProperty("model").GetString());
        Assert.Equal(0, root.GetProperty("temperature").GetInt32());
        Assert.Equal(1800, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("low", root.GetProperty("reasoning_effort").GetString());
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.TryGetProperty("tool_choice", out _));

        var jsonSchema = root.GetProperty("response_format").GetProperty("json_schema");
        Assert.Equal("json_schema", root.GetProperty("response_format").GetProperty("type").GetString());
        Assert.True(jsonSchema.GetProperty("strict").GetBoolean());
        var schema = jsonSchema.GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(
            new[] { "actions" },
            schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());
        var actionsSchema = schema.GetProperty("properties").GetProperty("actions");
        Assert.Equal(24, actionsSchema.GetProperty("maxItems").GetInt32());
        var items = actionsSchema.GetProperty("items");
        Assert.False(items.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(
            new[] { "name", "kind", "keys", "target_id", "target_name", "control_type", "description" },
            items.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());

        // Compact text-only UIA summary; no screenshots are sent.
        Assert.Contains("btn-save|Save|Save document|Button|Ctrl", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("image_url", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain("image", transport.LastRequestBody!, StringComparison.Ordinal);

        // The system prompt tells the compiler to skip generic OS window chrome.
        Assert.Contains("Ignore generic OS window chrome", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("System Menu Bar", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("Minimize", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("Maximize", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("title bar", transport.LastRequestBody!, StringComparison.Ordinal);
        var systemPrompt = document.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString() ?? string.Empty;
        Assert.Contains("Return at most 24 actions.", systemPrompt, StringComparison.Ordinal);
        Assert.Contains(
            "Keep description ultra-short (2-4 words, e.g. 'Press 1', 'Equals') and prioritize core operators/actions (equals, square, clear, add, subtract, multiply, divide, play_pause, save, find) alongside key digits so all 24 actions fit within budget.",
            systemPrompt,
            StringComparison.Ordinal);
        Assert.Contains("2-4 words", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.Contains("operators/actions", transport.LastRequestBody!, StringComparison.Ordinal);

        // The API key never lands in the request body or the run log.
        Assert.DoesNotContain("super-secret-key-999", transport.LastRequestBody!, StringComparison.Ordinal);
        Assert.DoesNotContain(runLog.Lines, line => line.Contains("super-secret-key-999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompileAsync_ParsesUpTo24ActionsWithoutTruncatingAt15()
    {
        var actions = Enumerable.Range(1, 26).Select(index => new
        {
            name = $"action_{index}",
            kind = "hotkey",
            keys = "ctrl+s",
            target_id = "",
            target_name = "",
            control_type = "",
            description = $"Action {index}"
        });
        var responseJson = JsonSerializer.Serialize(new { actions });
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(responseJson));
        var compiler = new GroqAppApiCompiler(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("calculator", Grounding(), CancellationToken.None);

        Assert.NotNull(spec);
        Assert.Equal(24, spec!.Actions.Count);
        Assert.Equal("action_1", spec.Actions[0].Name);
        Assert.Equal("action_24", spec.Actions[^1].Name);
        Assert.DoesNotContain(spec.Actions, action => action.Name == "action_25");
        Assert.Equal(24, GroqAppApiCompiler.MaxActions);
        Assert.Equal(1800, GroqAppApiCompiler.MaxTokens);
    }

    [Fact]
    public async Task CompileAsync_DefaultEndpoint_UsesGroqGptOss120b()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(ActionsJson));
        var compiler = new GroqAppApiCompiler(transport, secretStore: new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("notepad", Grounding(), CancellationToken.None);

        Assert.NotNull(spec);
        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", transport.LastRequest!.Endpoint.AbsoluteUri);
        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        Assert.Equal("openai/gpt-oss-120b", document.RootElement.GetProperty("model").GetString());
    }

    [Fact]
    public async Task CompileAsync_WithNoKey_ReturnsNullWithoutCallingTransport()
    {
        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(ActionsJson));
        var compiler = new GroqAppApiCompiler(transport, GptOssEndpoint, new FakeSecretStore(""));

        var spec = await compiler.CompileAsync("notepad", Grounding(), CancellationToken.None);

        Assert.Null(spec);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public async Task CompileAsync_OnHttpFailure_ReturnsNullSafely()
    {
        var transport = new RecordingTransport(new InvalidOperationException("503 unavailable"));
        var compiler = new GroqAppApiCompiler(transport, GptOssEndpoint, new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("notepad", Grounding(), CancellationToken.None);

        Assert.Null(spec);
        Assert.Equal(1, transport.CallCount);
    }

    [Fact]
    public async Task CompileAsync_OnTimeout_ReturnsNullSafely()
    {
        var transport = new RecordingTransport(new TaskCanceledException("simulated 12s timeout"));
        var compiler = new GroqAppApiCompiler(transport, GptOssEndpoint, new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("notepad", Grounding(), CancellationToken.None);

        Assert.Null(spec);
    }

    [Fact]
    public async Task CompileAsync_OnParseFailure_ReturnsNullSafely()
    {
        var transport = new RecordingTransport("this is not json");
        var compiler = new GroqAppApiCompiler(transport, GptOssEndpoint, new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("notepad", Grounding(), CancellationToken.None);

        Assert.Null(spec);
    }

    private static string SummaryContent(string requestBody)
    {
        using var document = JsonDocument.Parse(requestBody);
        return document.RootElement
            .GetProperty("messages")[1]
            .GetProperty("content")
            .GetString() ?? string.Empty;
    }

    [Fact]
    public async Task CompileAsync_SkipsWindowChrome_AndSendsControlsPastSlot60()
    {
        var grounding = new List<UIElement>
        {
            new UIElement
            {
                Id = "SystemMenuBar",
                Name = "System Menu Bar",
                ControlType = "MenuBar",
                BoundingBox = new BoundingBox { X = 0, Y = 0, Width = 120, Height = 24 }
            },
            new UIElement
            {
                Id = "Minimize",
                Name = "Minimize",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 600, Y = 0, Width = 40, Height = 24 }
            },
            new UIElement
            {
                Id = "Maximize",
                Name = "Maximize",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 640, Y = 0, Width = 40, Height = 24 }
            },
            new UIElement
            {
                Id = "Close",
                Name = "Close",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 680, Y = 0, Width = 40, Height = 24 }
            },
            new UIElement
            {
                Id = "TitleBar",
                Name = "Title Bar",
                ControlType = "TitleBar",
                BoundingBox = new BoundingBox { X = 120, Y = 0, Width = 480, Height = 24 }
            }
        };
        for (var index = 1; index <= 100; index++)
        {
            grounding.Add(new UIElement
            {
                Id = $"real-control-{index}",
                Name = $"Real {index}",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 0, Y = 30 + index, Width = 80, Height = 24 }
            });
        }

        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(ActionsJson));
        var compiler = new GroqAppApiCompiler(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("notepad", grounding, CancellationToken.None);

        Assert.NotNull(spec);
        Assert.Equal(90, GroqAppApiCompiler.MaxSummaryElements);
        var content = SummaryContent(transport.LastRequestBody!);
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2 + GroqAppApiCompiler.MaxSummaryElements, lines.Length);
        Assert.Contains(lines, line => line.StartsWith("real-control-80|", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.StartsWith("real-control-90|", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("real-control-91|", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("Minimize|", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("Maximize|", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("Close|", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("SystemMenuBar|", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("TitleBar|", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CompileAsync_KeepsChromeFallback_WhenRealControlsDoNotFillCap()
    {
        var grounding = new List<UIElement>
        {
            new UIElement
            {
                Id = "Minimize",
                Name = "Minimize",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 600, Y = 0, Width = 40, Height = 24 }
            },
            new UIElement
            {
                Id = "btn-save",
                Name = "Save",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 0, Y = 40, Width = 80, Height = 24 }
            }
        };

        var transport = new RecordingTransport(TestSupport.OpenAiContentResponse(ActionsJson));
        var compiler = new GroqAppApiCompiler(
            transport,
            GptOssEndpoint,
            new FakeSecretStore("k"));

        var spec = await compiler.CompileAsync("notepad", grounding, CancellationToken.None);

        Assert.NotNull(spec);
        var content = SummaryContent(transport.LastRequestBody!);
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("btn-save|Save|", lines[2], StringComparison.Ordinal);
        Assert.StartsWith("Minimize|Minimize|", lines[3], StringComparison.Ordinal);
    }
}
