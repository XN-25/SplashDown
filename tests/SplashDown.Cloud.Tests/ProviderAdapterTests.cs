using System.Text.Json;
using SplashDown.Cloud.Adapters;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

public class ProviderAdapterTests
{
    [Fact]
    public void Capabilities_MatchProviderMatrix()
    {
        var gemini = CreateGemini(new RecordingTransport(TestSupport.PlanJson));
        var groq = CreateGroq(new RecordingTransport(TestSupport.PlanJson));

        Assert.Equal(new ProviderCapabilities(true, true, false, true, true, true), gemini.Capabilities);
        Assert.Equal(new ProviderCapabilities(false, false, false, true, true), groq.Capabilities);

        Assert.True(gemini.Capabilities.SupportsThinking);
        Assert.False(groq.Capabilities.SupportsThinking);

        Assert.True(gemini.Capabilities.SupportsVideo);
        Assert.False(groq.Capabilities.SupportsVideo);
    }

    [Fact]
    public async Task Groq_IsTextOnly_NeverSendsImages_AndUsesBearerAuth()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateGroq(transport, new FakeSecretStore("groq-key"));

        var response = await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        Assert.Single(response.Intents);
        var body = transport.LastRequestBody!;
        Assert.DoesNotContain("image_url", body, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(TestSupport.ScreenshotBytes), body);
        Assert.Equal("Bearer groq-key", transport.LastRequest!.Headers["Authorization"]);
        Assert.Equal(
            "https://api.groq.com/openai/v1/chat/completions",
            transport.LastRequest.Endpoint.AbsoluteUri);
    }

    [Fact]
    public async Task Groq_Qwen_DeclaresVision_AttachesOneScreenshot_AndSendsReasoningEffortNone()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateGroqQwen(transport, new FakeSecretStore("groq-key"));
        var secondScreenshot = new byte[] { 5, 6, 7, 8 };
        var request = TestSupport.Request(TestSupport.VideoBytes) with
        {
            Screenshots = [TestSupport.ScreenshotBytes, secondScreenshot]
        };

        var response = await adapter.PlanAsync(request, CancellationToken.None);

        Assert.Single(response.Intents);
        Assert.True(adapter.Capabilities.SupportsImages);
        Assert.False(adapter.Capabilities.SupportsVideo);
        Assert.Equal("qwen/qwen3.8-27b", adapter.Model);
        var body = transport.LastRequestBody!;
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert.Equal("qwen/qwen3.8-27b", root.GetProperty("model").GetString());
        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());
        var imageParts = root.GetProperty("messages")[1]
            .GetProperty("content")
            .EnumerateArray()
            .Where(part => part.TryGetProperty("type", out var type) &&
                           type.GetString() == "image_url")
            .ToList();
        var image = Assert.Single(imageParts);
        Assert.Contains(
            Convert.ToBase64String(TestSupport.ScreenshotBytes),
            image.GetProperty("image_url").GetProperty("url").GetString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            Convert.ToBase64String(secondScreenshot),
            body,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            Convert.ToBase64String(TestSupport.VideoBytes),
            body,
            StringComparison.Ordinal);
        Assert.Equal("Bearer groq-key", transport.LastRequest!.Headers["Authorization"]);
    }

    [Fact]
    public async Task Groq_Qwen_WithEnableThinking_SendsLowReasoningEffort()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateGroqQwen(transport, new FakeSecretStore("groq-key"));
        var request = TestSupport.Request() with { EnableThinking = true };

        await adapter.PlanAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        Assert.Equal(
            "low",
            document.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task Groq_GptOss_SendsLowReasoningEffort()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateGroq(transport, new FakeSecretStore("groq-key"));
        var request = TestSupport.Request() with { EnableThinking = true };

        await adapter.PlanAsync(request, CancellationToken.None);

        Assert.False(adapter.Capabilities.SupportsImages);
        var body = transport.LastRequestBody!;
        Assert.DoesNotContain("image_url", body, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(TestSupport.ScreenshotBytes), body);
        using var document = JsonDocument.Parse(body);
        Assert.Equal("low", document.RootElement.GetProperty("reasoning_effort").GetString());
        Assert.Equal(850, document.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Groq_Models_SendResponseFormatWithoutToolsOrToolChoice(bool qwen)
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        GroqProviderAdapter adapter = qwen
            ? CreateGroqQwen(transport, new FakeSecretStore("groq-key"))
            : CreateGroq(transport, new FakeSecretStore("groq-key"));

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var root = document.RootElement;
        var expectedMaxTokens = qwen ? 512 : 850;
        Assert.Equal(expectedMaxTokens, root.GetProperty("max_tokens").GetInt32());
        Assert.True(root.TryGetProperty("response_format", out var responseFormat));
        Assert.False(root.TryGetProperty("tools", out _));
        Assert.False(root.TryGetProperty("tool_choice", out _));

        var schema = responseFormat.GetProperty("json_schema").GetProperty("schema");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Contains(
            "answer",
            schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()));
        Assert.True(schema.GetProperty("properties").TryGetProperty("answer", out var answerSchema));
        Assert.Equal(JsonValueKind.Array, answerSchema.GetProperty("type").ValueKind);
        var required = schema
            .GetProperty("properties")
            .GetProperty("intents")
            .GetProperty("items")
            .GetProperty("required")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        Assert.Equal(["actionType", "target", "parameters"], required);
    }

    [Fact]
    public async Task Gemini_AttachesVideo_AndDeclaresResponseSchema()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateGemini(transport);

        var response = await adapter.PlanAsync(
            TestSupport.Request(TestSupport.VideoBytes),
            CancellationToken.None);

        Assert.True(response.UsedVideo);
        Assert.Single(response.Intents);
        Assert.Equal("click_element", response.Intents[0].ActionType);
        Assert.Equal("btn-submit", response.Intents[0].Target);
        Assert.Equal("user requested", response.Intents[0].Parameters["reason"]);

        var body = transport.LastRequestBody!;

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        var inlineData = root.GetProperty("contents")[0]
            .GetProperty("parts")
            .EnumerateArray()
            .Where(part => part.TryGetProperty("inlineData", out _))
            .Select(part => part.GetProperty("inlineData"))
            .ToList();

        Assert.Contains(
            inlineData,
            data => data.GetProperty("mimeType").GetString() == "image/png" &&
                    data.GetProperty("data").GetString() ==
                        Convert.ToBase64String(TestSupport.ScreenshotBytes));
        Assert.Contains(
            inlineData,
            data => data.GetProperty("mimeType").GetString() == "video/mp4" &&
                    data.GetProperty("data").GetString() ==
                        Convert.ToBase64String(TestSupport.VideoBytes));

        var generationConfig = root.GetProperty("generationConfig");
        Assert.Equal("application/json", generationConfig.GetProperty("responseMimeType").GetString());

        var schema = generationConfig.GetProperty("responseSchema");
        Assert.Equal("OBJECT", schema.GetProperty("type").GetString());
        Assert.True(schema.GetProperty("properties").TryGetProperty("answer", out var answerSchema));
        Assert.Equal("STRING", answerSchema.GetProperty("type").GetString());
        Assert.True(schema.GetProperty("properties").TryGetProperty("intents", out var intents));
        Assert.Equal("ARRAY", intents.GetProperty("type").GetString());
        Assert.Equal(5, intents.GetProperty("maxItems").GetInt32());
        var systemInstruction = root.GetProperty("systemInstruction")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        Assert.Contains("1 to 5", systemInstruction, StringComparison.Ordinal);
        Assert.Contains("fresh screenshot", systemInstruction, StringComparison.Ordinal);
        Assert.Contains("NEVER click or type greetings", systemInstruction, StringComparison.Ordinal);
        Assert.Contains(
            "answer directly from the screenshot using the answer field",
            systemInstruction,
            StringComparison.Ordinal);
        Assert.Contains("NEVER click or type into an AI chat box", systemInstruction, StringComparison.Ordinal);
        Assert.Contains("limited to 2 opens in any 8 seconds", systemInstruction, StringComparison.Ordinal);
        Assert.Contains(
            "Ending or submitting a quiz, test, or exam (End Quiz, End Test, End Exam, Finish Attempt, Submit Quiz/Test/Exam) requires the user's confirmation",
            systemInstruction,
            StringComparison.Ordinal);
        Assert.Contains(
            "Allowed actionType values: click_element(target), click_coords(x,y), type_text(target?,text,replace?), key_combo(keys, e.g. \"alt+tab\",\"enter\",\"ctrl+s\"), scroll(direction,amount?,x?,y?), launch_app(app), open_url(url), open_file(path), focus_window(app), system_power(action: lock|sleep|restart|shutdown).",
            systemInstruction,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Groq_ParsesStructuredVisibleScreenAnswerWithoutIntents()
    {
        const string answer = "Combinations are used because order does not matter.";
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(
                """{"answer":"Combinations are used because order does not matter.","intents":[]}"""));
        var adapter = CreateGroq(transport, new FakeSecretStore("groq-key"));

        var response = await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        Assert.Empty(response.Intents);
        Assert.True(response.IsAnswer);
        Assert.Equal(answer, response.AnswerText);
    }

    [Fact]
    public async Task Gemini_ParsesStructuredVisibleScreenAnswerWithoutIntents()
    {
        const string answer = "Combinations are used because order does not matter.";
        var transport = new RecordingTransport(
            GeminiTextEnvelope(
                """{"answer":"Combinations are used because order does not matter.","intents":[]}"""));
        var adapter = CreateGemini(transport);

        var response = await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        Assert.Empty(response.Intents);
        Assert.True(response.IsAnswer);
        Assert.Equal(answer, response.AnswerText);
    }

    [Theory]
    [InlineData(false, """{"intents":[],"answer":null}""")]
    [InlineData(true, """{"intents":[],"answer":null}""")]
    [InlineData(false, """{"intents":[]}""")]
    [InlineData(true, """{"intents":[]}""")]
    public async Task EmptyIntentsWithoutAnswer_ReturnsEmptyResponseWithoutThrowing(
        bool gemini,
        string payload)
    {
        var transport = new RecordingTransport(
            gemini ? GeminiTextEnvelope(payload) : TestSupport.OpenAiContentResponse(payload));
        ProviderAdapterBase adapter = gemini
            ? CreateGemini(transport)
            : CreateGroq(transport, new FakeSecretStore("groq-key"));

        var response = await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        Assert.Empty(response.Intents);
        Assert.False(response.IsAnswer);
        Assert.Null(response.AnswerText);
    }

    [Fact]
    public async Task Gemini_UsesDeclaredKeyHeaderAndConfiguredEndpoint()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateGemini(transport, new FakeSecretStore("gemini-key"));

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        var request = transport.LastRequest!;
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/test-gemini:generateContent",
            request.Endpoint.AbsoluteUri);
        Assert.Equal("gemini-key", request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("gemini-key", request.Body);
    }

    [Fact]
    public async Task MalformedResponse_ThrowsAndRouterFallsBackToNoop()
    {
        var transport = new RecordingTransport("this is not valid json");
        var adapter = CreateGemini(transport);

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => adapter.PlanAsync(TestSupport.Request(), CancellationToken.None));

        var router = new ProviderRouter(new IProviderAdapter[] { adapter });
        var intent = await router.PlanAsync(
            "Click the submit button",
            TestSupport.Grounding());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(string.Empty, intent.Target);
        Assert.Empty(intent.Parameters);
    }

    [Fact]
    public async Task MissingKey_ThrowsWithoutSendingRequest()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateGroq(transport, new FakeSecretStore("   "));

        await Assert.ThrowsAsync<CloudPlannerException>(
            () => adapter.PlanAsync(TestSupport.Request(), CancellationToken.None));

        Assert.Equal(0, transport.CallCount);
    }

    [Fact]
    public async Task KeyIsReadAtCallTime()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiToolCallResponse(TestSupport.PlanJson));
        var secretStore = new FakeSecretStore("first-key");
        var adapter = CreateGroq(transport, secretStore);

        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);
        secretStore.SetKey("second-key");
        await adapter.PlanAsync(TestSupport.Request(), CancellationToken.None);

        Assert.Equal(2, secretStore.ReadCount);
        Assert.Equal("Bearer first-key", transport.Requests[0].Headers["Authorization"]);
        Assert.Equal("Bearer second-key", transport.Requests[1].Headers["Authorization"]);
        Assert.DoesNotContain("first-key", transport.Requests[0].Body);
        Assert.DoesNotContain("second-key", transport.Requests[1].Body);
    }

    [Fact]
    public async Task Gemini_SerializeNonFiniteGroundingWithoutThrowing()
    {
        var request = TestSupport.Request() with
        {
            Grounding =
            [
                .. TestSupport.Grounding(),
                new SplashDown.Core.Models.UIElement
                {
                    Id = "btn-nan",
                    Name = "Broken",
                    ControlType = "Button",
                    BoundingBox = new SplashDown.Core.Models.BoundingBox
                    {
                        X = double.NaN,
                        Y = double.PositiveInfinity,
                        Width = double.NegativeInfinity,
                        Height = 0
                    }
                }
            ]
        };

        var geminiTransport = new RecordingTransport(TestSupport.PlanJson);
        var gemini = CreateGemini(geminiTransport);
        await gemini.PlanAsync(request, CancellationToken.None);

        foreach (var body in new[]
                 {
                     geminiTransport.LastRequestBody!
                 })
        {
            Assert.DoesNotContain("NaN", body, StringComparison.Ordinal);
            Assert.DoesNotContain("Infinity", body, StringComparison.Ordinal);
            using var document = JsonDocument.Parse(body);
            Assert.NotEqual(JsonValueKind.Undefined, document.RootElement.ValueKind);
        }
    }

    [Fact]
    public async Task BuildUserText_CapsGroundingAt80Elements_AndFiltersNoise()
    {
        var grounding = new List<SplashDown.Core.Models.UIElement>
        {
            new()
            {
                Id = "empty-pane",
                Name = "",
                ControlType = "Pane",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 0, Y = 0, Width = 50, Height = 50
                }
            },
            new()
            {
                Id = "zero-area",
                Name = "Hidden",
                ControlType = "Button",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 0, Y = 0, Width = 0, Height = 40
                }
            },
            new()
            {
                Id = "long-name",
                Name = new string('N', 90),
                ControlType = "Button",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 1.4, Y = 2.6, Width = 30.5, Height = 12.2
                }
            },
            new()
            {
                Id = "empty-interactive",
                Name = "",
                ControlType = "ControlType.Button",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 4, Y = 5, Width = 16, Height = 8
                }
            }
        };

        for (var i = 0; i < 120; i++)
        {
            grounding.Add(new SplashDown.Core.Models.UIElement
            {
                Id = $"item-{i}",
                Name = $"Item {i}",
                ControlType = "Text",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = i, Y = i, Width = 10, Height = 20
                }
            });
        }

        var request = TestSupport.Request() with { Grounding = grounding };
        var transport = new RecordingTransport(
            """{"intents":[{"actionType":"click_element","target":"item-0","parameters":{}}]}""");
        var adapter = CreateGemini(transport);

        await adapter.PlanAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var userText = document.RootElement
            .GetProperty("contents")[0]
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        const string marker = "UI element map: ";
        var markerIndex = userText.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0);
        using var mapDocument = JsonDocument.Parse(userText[(markerIndex + marker.Length)..]);
        var map = mapDocument.RootElement.EnumerateArray().ToList();

        Assert.Equal(40, map.Count);
        Assert.DoesNotContain(map, item => item.GetProperty("id").GetString() == "empty-pane");
        Assert.DoesNotContain(map, item => item.GetProperty("id").GetString() == "zero-area");
        Assert.Equal("long-name", map[0].GetProperty("id").GetString());
        Assert.Equal(60, map[0].GetProperty("name").GetString()!.Length);
        Assert.Equal(1d, map[0].GetProperty("boundingBox").GetProperty("x").GetDouble());
        Assert.Equal(3d, map[0].GetProperty("boundingBox").GetProperty("y").GetDouble());
        Assert.Equal("empty-interactive", map[1].GetProperty("id").GetString());
        Assert.All(map, item =>
        {
            Assert.True(item.GetProperty("name").GetString()!.Length <= 60);
            var box = item.GetProperty("boundingBox");
            Assert.Equal(Math.Round(box.GetProperty("x").GetDouble()), box.GetProperty("x").GetDouble());
            Assert.Equal(Math.Round(box.GetProperty("y").GetDouble()), box.GetProperty("y").GetDouble());
            Assert.Equal(Math.Round(box.GetProperty("width").GetDouble()), box.GetProperty("width").GetDouble());
            Assert.Equal(Math.Round(box.GetProperty("height").GetDouble()), box.GetProperty("height").GetDouble());
        });
    }

    [Fact]
    public async Task PlannerGrounding_CapsAtFortyAndPrioritizesGoalControlsWithNormalizedBounds()
    {
        var grounding = Enumerable.Range(0, 100)
            .Select(index => new UIElement
            {
                Id = $"label-{index}",
                Name = $"General label {index}",
                ControlType = "Text",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 100 + index,
                    Y = 50 + index,
                    Width = 20,
                    Height = 12
                }
            })
            .Concat(Enumerable.Range(0, 23).Select(index => new UIElement
            {
                Id = $"button-{index}",
                Name = $"Button {index}",
                ControlType = "Button",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 120 + index,
                    Y = 80 + index,
                    Width = 30,
                    Height = 18
                }
            }))
            .Append(new UIElement
            {
                Id = "unlabeled-group",
                Name = string.Empty,
                ControlType = "ControlType.Group",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 110,
                    Y = 60,
                    Width = 400,
                    Height = 300
                }
            })
            .Append(new UIElement
            {
                Id = "target-payment-history",
                Name = "Payment history",
                ControlType = "TabItem",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 420,
                    Y = 290,
                    Width = 64,
                    Height = 48
                }
            })
            .ToArray();
        var request = TestSupport.Request() with
        {
            UserCommand = "open payment history",
            Grounding = grounding,
            FrameX = 100,
            FrameY = 50,
            FrameWidth = 640,
            FrameHeight = 480
        };
        var transport = new RecordingTransport("""{"intents":[]}""");
        var adapter = CreateGemini(transport);

        await adapter.PlanAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var text = document.RootElement
            .GetProperty("contents")[0]
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        const string marker = "UI element map: ";
        var offset = text.IndexOf(marker, StringComparison.Ordinal);
        using var mapDocument = JsonDocument.Parse(text[(offset + marker.Length)..]);
        var map = mapDocument.RootElement.EnumerateArray().ToList();

        Assert.Equal(40, map.Count);
        Assert.Equal("target-payment-history", map[0].GetProperty("id").GetString());
        var bounds = map[0].GetProperty("boundingBox");
        Assert.Equal(0.5d, bounds.GetProperty("x").GetDouble());
        Assert.Equal(0.5d, bounds.GetProperty("y").GetDouble());
        Assert.Equal(0.1d, bounds.GetProperty("width").GetDouble());
        Assert.Equal(0.1d, bounds.GetProperty("height").GetDouble());
        Assert.DoesNotContain(map, item => item.GetProperty("id").GetString() == "unlabeled-group");
    }

    [Fact]
    public async Task Groq_CompactsUserPromptAndSystemInstructions_WhilePreservingRules()
    {
        var grounding = new List<UIElement>
        {
            new()
            {
                Id = "long-name",
                Name = "  Very   long\tname with lots of whitespace that should collapse then truncate  ",
                ControlType = "Button",
                BoundingBox = new SplashDown.Core.Models.BoundingBox
                {
                    X = 130,
                    Y = 90,
                    Width = 30,
                    Height = 18
                }
            }
        };
        grounding.AddRange(Enumerable.Range(0, 100).Select(index => new UIElement
        {
            Id = $"label-{index}",
            Name = $"General label {index}",
            ControlType = "Text",
            BoundingBox = new SplashDown.Core.Models.BoundingBox
            {
                X = 100 + index,
                Y = 50 + index,
                Width = 20,
                Height = 12
            }
        }));
        grounding.AddRange(Enumerable.Range(0, 23).Select(index => new UIElement
        {
            Id = $"button-{index}",
            Name = $"Button {index}",
            ControlType = "Button",
            BoundingBox = new SplashDown.Core.Models.BoundingBox
            {
                X = 120 + index,
                Y = 80 + index,
                Width = 30,
                Height = 18
            }
        }));
        grounding.Add(new UIElement
        {
            Id = "unlabeled-group",
            Name = string.Empty,
            ControlType = "ControlType.Group",
            BoundingBox = new SplashDown.Core.Models.BoundingBox
            {
                X = 110,
                Y = 60,
                Width = 400,
                Height = 300
            }
        });
        grounding.Add(new UIElement
        {
            Id = "target-payment-history",
            Name = "Payment history",
            ControlType = "TabItem",
            BoundingBox = new SplashDown.Core.Models.BoundingBox
            {
                X = 420,
                Y = 290,
                Width = 64,
                Height = 48
            }
        });
        var request = TestSupport.Request() with
        {
            UserCommand = "open payment history",
            Grounding = grounding,
            History = Enumerable.Range(0, 12).Select(index => $"click_element step-{index}").ToArray(),
            FrameX = 100,
            FrameY = 50,
            FrameWidth = 640,
            FrameHeight = 480
        };
        const string mapHeader = "UI element map: id|name|controlType|x,y,w,h";
        const string searchTip =
            "When what you are looking for is not immediately visible, strongly prefer using Ctrl+F on websites and documents to find it instantly, or use the site's or app's built-in search bar or scroll down to bring it into view. If an in-page or in-app search keyword yields no matches, try alternative keywords or synonyms (for in-page Ctrl+F and in-app search bars only, never browser address-bar search) to locate the target. " +
            "Modal/menu first: if a blocking popup or error dialog (OK/Cancel) or an open dropdown/file menu is visible, click its button or press esc to clear it before clicking tabs or editors underneath. " +
            "Browser select dropdowns: to pick an option from a webpage dropdown (ComboBox / select element) when popup items aren't clickable tags, NEVER click options inside the floating popup list — focus changes auto-close it before clicks land. Instead pass the select tag directly to type(tag=..., text=\"exact option text\") (or click the dropdown once and use down + enter), then inspect the updated screenshot to verify the option is selected before clicking Submit. " +
            "Replace shortcut: in Notepad and editors, use ctrl+h for Find &amp; Replace (never ctrl+r).";

        var qwenTransport = new RecordingTransport(
            TestSupport.OpenAiContentResponse("{\"intents\":[]}"));
        var qwen = CreateGroqQwen(qwenTransport, new FakeSecretStore("groq-key"));
        await qwen.PlanAsync(request, CancellationToken.None);

        using var qwenDocument = JsonDocument.Parse(qwenTransport.LastRequestBody!);
        var qwenRoot = qwenDocument.RootElement;
        var system = qwenRoot
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString()!;
        Assert.InRange(system.Length, 1000, 3000);
        Assert.Contains("Allowed actionType values:", system, StringComparison.Ordinal);
        Assert.Contains("open_url", system, StringComparison.Ordinal);
        Assert.Contains("Achieved/unable", system, StringComparison.Ordinal);
        Assert.Contains("answer", system, StringComparison.Ordinal);
        Assert.Contains("No shell commands/text.", system, StringComparison.Ordinal);
        Assert.Contains("NEVER click/type an AI chat box", system, StringComparison.Ordinal);
        Assert.Contains("End Quiz", system, StringComparison.Ordinal);
        Assert.Contains("https://www.bing.com/search?q=greenwashing", system, StringComparison.Ordinal);
        Assert.Contains("max 2 opens/8s", system, StringComparison.Ordinal);
        Assert.Contains(searchTip, system, StringComparison.Ordinal);
        Assert.Equal(512, qwenRoot.GetProperty("max_tokens").GetInt32());
        Assert.False(qwenRoot.TryGetProperty("tools", out _));
        Assert.False(qwenRoot.TryGetProperty("tool_choice", out _));

        var userText = qwenRoot
            .GetProperty("messages")[1]
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString()!;
        Assert.DoesNotContain("\"boundingBox\"", userText, StringComparison.Ordinal);
        var headerIndex = userText.IndexOf(mapHeader, StringComparison.Ordinal);
        Assert.True(headerIndex >= 0);
        var lines = userText[(headerIndex + mapHeader.Length)..]
            .Trim()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(20, lines.Length);
        Assert.Equal(
            "target-payment-history|Payment history|TabItem|0.5,0.5,0.1,0.1",
            lines[0]);
        Assert.DoesNotContain(lines, line => line.StartsWith("unlabeled-group|", StringComparison.Ordinal));
        var longNameLine = Assert.Single(
            lines.Where(line => line.StartsWith("long-name|", StringComparison.Ordinal)));
        var fields = longNameLine.Split('|');
        Assert.Equal(4, fields.Length);
        Assert.Equal(35, fields[1].Length);
        Assert.DoesNotContain("  ", fields[1], StringComparison.Ordinal);
        Assert.DoesNotContain("\t", fields[1], StringComparison.Ordinal);

        Assert.Contains("Completed steps:", userText, StringComparison.Ordinal);
        Assert.DoesNotContain("step-0", userText, StringComparison.Ordinal);
        Assert.Contains("step-4", userText, StringComparison.Ordinal);
        Assert.Contains("step-11", userText, StringComparison.Ordinal);

        var gptOssTransport = new RecordingTransport(
            TestSupport.OpenAiContentResponse("{\"intents\":[]}"));
        var gptOss = CreateGroq(gptOssTransport, new FakeSecretStore("groq-key"));
        await gptOss.PlanAsync(request, CancellationToken.None);
        using var gptOssDocument = JsonDocument.Parse(gptOssTransport.LastRequestBody!);
        var gptOssUserText = gptOssDocument.RootElement
            .GetProperty("messages")[1]
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString()!;
        var gptOssHeaderIndex = gptOssUserText.IndexOf(mapHeader, StringComparison.Ordinal);
        var gptOssLines = gptOssUserText[(gptOssHeaderIndex + mapHeader.Length)..]
            .Trim()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(40, gptOssLines.Length);
        Assert.Equal(
            "target-payment-history|Payment history|TabItem|0.5,0.5,0.1,0.1",
            gptOssLines[0]);
    }

    [Fact]
    public async Task Groq_CompressesValidPngScreenshotToJpeg()
    {
        const string validPng =
            "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAcSURBVDhPY/hPIWBAFyAVjBowagAIjBowGAwAAF14/C6S1TgxAAAAAElFTkSuQmCC";
        var png = Convert.FromBase64String(validPng);
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateGroqQwen(transport, new FakeSecretStore("groq-key"));
        var request = TestSupport.Request() with { Screenshots = [png] };

        await adapter.PlanAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var root = document.RootElement;
        Assert.Equal(512, root.GetProperty("max_tokens").GetInt32());
        var content = root.GetProperty("messages")[1].GetProperty("content");
        var image = Assert.Single(
            content.EnumerateArray().Where(part =>
                part.TryGetProperty("type", out var type) &&
                type.GetString() == "image_url"));
        var url = image.GetProperty("image_url").GetProperty("url").GetString()!;
        const string prefix = "data:image/jpeg;base64,";
        Assert.StartsWith(prefix, url, StringComparison.Ordinal);
        var encoded = Convert.FromBase64String(url[prefix.Length..]);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, encoded[..3]);
        Assert.DoesNotContain(Convert.ToBase64String(png), url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Groq_Qwen_SkipsZeroByteScreenshot()
    {
        var transport = new RecordingTransport(
            TestSupport.OpenAiContentResponse(TestSupport.PlanJson));
        var adapter = CreateGroqQwen(transport, new FakeSecretStore("groq-key"));
        var request = TestSupport.Request() with
        {
            Screenshots = [TestSupport.ScreenshotBytes, Array.Empty<byte>(), Array.Empty<byte>()]
        };

        await adapter.PlanAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var content = document.RootElement
            .GetProperty("messages")[1]
            .GetProperty("content");
        var imageParts = content
            .EnumerateArray()
            .Where(part => part.TryGetProperty("type", out var type) &&
                           type.GetString() == "image_url")
            .ToList();
        // Qwen MaxScreenshots is 1, so only the first non-empty screenshot is encoded.
        Assert.Single(imageParts);
        Assert.Contains(
            Convert.ToBase64String(TestSupport.ScreenshotBytes),
            imageParts[0].GetProperty("image_url").GetProperty("url").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gemini_SkipsZeroByteScreenshot()
    {
        var transport = new RecordingTransport(TestSupport.PlanJson);
        var adapter = CreateGemini(transport);
        var request = TestSupport.Request() with
        {
            Screenshots = [Array.Empty<byte>(), TestSupport.ScreenshotBytes, Array.Empty<byte>()]
        };

        await adapter.PlanAsync(request, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var parts = document.RootElement
            .GetProperty("contents")[0]
            .GetProperty("parts")
            .EnumerateArray()
            .Where(part => part.TryGetProperty("inlineData", out _))
            .Select(part => part.GetProperty("inlineData"))
            .ToList();
        // Only the non-empty screenshot is encoded; zero-byte ones are skipped.
        Assert.Single(parts);
        Assert.Equal(
            Convert.ToBase64String(TestSupport.ScreenshotBytes),
            parts[0].GetProperty("data").GetString());
    }

    [Fact]
    public async Task Gemini_Tiebreaker_UsesFlashLiteLowThinkingAndParsesAchieved()
    {
        var transport = new RecordingTransport(
            """{"achieved":true,"missing":""}""");
        var adapter = new GeminiProviderAdapter(
            transport,
            new ProviderEndpoint(
                "gemini",
                GeminiProviderAdapter.TiebreakModelId,
                "https://generativelanguage.googleapis.com/v1beta/models"),
            new FakeSecretStore("tie-key"),
            thinkingLevel: "low");

        var result = await adapter.VerifyGoalTiebreakAsync(
            "send the message and tell me the reply",
            TestSupport.ScreenshotBytes,
            ["click_element btn-send", "type_text \"hello\""],
            "Message sent: hello",
            CancellationToken.None);

        Assert.True(result.Achieved);
        Assert.Null(result.MissingReason);
        Assert.Equal("gemini-3.5-flash-lite", GeminiProviderAdapter.TiebreakModelId);
        Assert.Equal("low", adapter.ThinkingLevel);

        var request = transport.LastRequest!;
        Assert.Equal(
            "https://generativelanguage.googleapis.com/v1beta/models/gemini-3.5-flash-lite:generateContent",
            request.Endpoint.AbsoluteUri);
        Assert.Equal("tie-key", request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("tie-key", request.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("gemma-4", request.Body, StringComparison.OrdinalIgnoreCase);

        using var document = JsonDocument.Parse(request.Body);
        var root = document.RootElement;
        var generationConfig = root.GetProperty("generationConfig");
        Assert.Equal(
            "application/json",
            generationConfig.GetProperty("responseMimeType").GetString());
        Assert.Equal(
            "low",
            generationConfig.GetProperty("thinkingConfig").GetProperty("thinkingLevel").GetString());
        var schema = generationConfig.GetProperty("responseSchema");
        Assert.Equal("BOOLEAN", schema.GetProperty("properties").GetProperty("achieved").GetProperty("type").GetString());
        Assert.Equal("STRING", schema.GetProperty("properties").GetProperty("missing").GetProperty("type").GetString());
        var required = schema.GetProperty("required")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        Assert.Contains("achieved", required);
        Assert.Contains("missing", required);

        var parts = root.GetProperty("contents")[0].GetProperty("parts").EnumerateArray().ToList();
        var prompt = string.Join(
            "\n",
            parts.Where(part => part.TryGetProperty("text", out _))
                .Select(part => part.GetProperty("text").GetString()));
        Assert.Contains("send the message and tell me the reply", prompt, StringComparison.Ordinal);
        Assert.Contains("click_element btn-send", prompt, StringComparison.Ordinal);
        Assert.Contains("Message sent: hello", prompt, StringComparison.Ordinal);
        Assert.Contains("AFTER", prompt, StringComparison.Ordinal);
        var image = parts
            .Select(part => part.TryGetProperty("inlineData", out var inlineData) ? inlineData : default)
            .First(data => data.ValueKind == JsonValueKind.Object);
        Assert.Equal(
            Convert.ToBase64String(TestSupport.ScreenshotBytes),
            image.GetProperty("data").GetString());
    }

    [Fact]
    public async Task Gemini_Tiebreaker_ParsesFalseAndMissingReasonFromCandidateEnvelope()
    {
        var content =
            """{"achieved":false,"missing":"Press Send to submit the message"}""";
        var response = JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new
                    {
                        parts = new[] { new { text = content } }
                    }
                }
            }
        });
        var transport = new RecordingTransport(response);
        var adapter = new GeminiProviderAdapter(
            transport,
            new ProviderEndpoint(
                "gemini",
                GeminiProviderAdapter.TiebreakModelId,
                "https://generativelanguage.googleapis.com/v1beta/models"),
            new FakeSecretStore("tie-key"),
            thinkingLevel: "low");

        var result = await adapter.VerifyGoalTiebreakAsync(
            "send the message",
            TestSupport.ScreenshotBytes,
            ["type_text \"hello\""],
            null,
            CancellationToken.None);

        Assert.False(result.Achieved);
        Assert.Equal("Press Send to submit the message", result.MissingReason);
    }

    private static string GeminiTextEnvelope(string text)
    {
        return JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    content = new { parts = new[] { new { text } } },
                    finishReason = "STOP"
                }
            }
        });
    }

    private static GeminiProviderAdapter CreateGemini(
        RecordingTransport transport,
        FakeSecretStore? secretStore = null)
    {
        return new GeminiProviderAdapter(
            transport,
            TestSupport.GeminiEndpoint,
            secretStore ?? new FakeSecretStore("gemini-key"));
    }

    private static GroqProviderAdapter CreateGroq(
        RecordingTransport transport,
        FakeSecretStore? secretStore = null)
    {
        return new GroqProviderAdapter(
            transport,
            TestSupport.GroqEndpoint,
            secretStore ?? new FakeSecretStore("groq-key"));
    }

    private static GroqProviderAdapter CreateGroqQwen(
        RecordingTransport transport,
        FakeSecretStore? secretStore = null)
    {
        return new GroqProviderAdapter(
            transport,
            TestSupport.GroqQwenEndpoint,
            secretStore ?? new FakeSecretStore("groq-key"));
    }
}
