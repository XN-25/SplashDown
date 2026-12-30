using System.Text.Json;
using SplashDown.Cloud.Decisions;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Tests;

public class GeminiDecisionClientTests
{
    private sealed class SequenceTransport : ICloudTransport
    {
        private readonly Queue<Func<ProviderHttpRequest, Task<string>>> _steps = new();

        public SequenceTransport(params Func<ProviderHttpRequest, Task<string>>[] steps)
        {
            foreach (var step in steps)
            {
                _steps.Enqueue(step);
            }
        }

        public List<ProviderHttpRequest> Requests { get; } = [];

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            throw new InvalidOperationException("Decision client must send routed requests.");
        }

        public Task<string> SendAsync(ProviderHttpRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var step = _steps.Count > 0
                ? _steps.Dequeue()
                : _ => Task.FromException<string>(
                    new InvalidOperationException("Unexpected extra transport call."));
            return step(request);
        }
    }

    [Fact]
    public async Task VerifyGoalAsync_PostsWireShape_AndParsesNoul()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.91,"confidence":0.88,"reason":"Saved banner is visible."}}}""");
        var secrets = new FakeSecretStore("decision-secret-key");
        var log = new RecordingRunLog();
        var client = new GeminiDecisionClient(transport, secrets, log);
        var before = new byte[] { 1, 2, 3, 4 };
        var after = new byte[] { 5, 6, 7, 8 };

        var judgment = await client.VerifyGoalAsync(
            "Save the note",
            before,
            after,
            ["click_element btn-save"],
            CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        Assert.True(judgment.Achieved);
        Assert.Equal(0.91, judgment.Probability, 3);
        Assert.Equal(0.88, judgment.Confidence, 3);
        Assert.Equal("Saved banner is visible.", judgment.Reason);
        Assert.Equal(1, transport.CallCount);

        var request = transport.LastRequest!;
        Assert.Equal(GeminiDecisionClient.DefaultEndpoint, request.Endpoint.AbsoluteUri);
        Assert.Equal("decision-secret-key", request.Headers["x-goog-api-key"]);
        Assert.DoesNotContain("decision-secret-key", request.Body!, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(request.Body!);
        var root = document.RootElement;
        Assert.Equal("gemini-decision-2", root.GetProperty("model").GetString());

        var input = root.GetProperty("input");
        Assert.Equal(4, input.GetArrayLength());
        Assert.Equal("text", input[0].GetProperty("type").GetString());
        Assert.Contains("Save the note", input[0].GetProperty("text").GetString()!, StringComparison.Ordinal);
        Assert.DoesNotContain("click_element btn-save", input[0].GetProperty("text").GetString()!, StringComparison.Ordinal);
        Assert.Equal("image", input[1].GetProperty("type").GetString());
        Assert.Equal(
            Convert.ToBase64String(before),
            input[1].GetProperty("data").GetString());
        Assert.Equal(
            "image/png",
            input[1].GetProperty("mime_type").GetString());
        Assert.Equal("medium", input[1].GetProperty("resolution").GetString());
        Assert.Equal("text", input[2].GetProperty("type").GetString());
        Assert.Equal("AFTER screenshot:", input[2].GetProperty("text").GetString());
        Assert.Equal(
            Convert.ToBase64String(after),
            input[3].GetProperty("data").GetString());
        Assert.Equal("medium", input[3].GetProperty("resolution").GetString());

        // Exact Decisions API v1beta wire vocabulary: never the
        // generateContent inlineData/mimeType shape or a choices array.
        Assert.Contains("\"type\":\"text\"", request.Body!, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"image\"", request.Body!, StringComparison.Ordinal);
        Assert.Contains("\"mime_type\"", request.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("inlineData", request.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("mimeType", request.Body!, StringComparison.Ordinal);
        Assert.DoesNotContain("\"choices\"", request.Body!, StringComparison.Ordinal);

        var question = root.GetProperty("questions").GetProperty("goal_achieved");
        Assert.Equal("noul", question.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(question.GetProperty("instructions").GetString()));
        Assert.Contains(
            "For writing/typing tasks, verify the text forms a complete thought ending in punctuation (. ! ?) rather than trailing off mid-sentence onto blank space",
            input[0].GetProperty("text").GetString()!,
            StringComparison.Ordinal);
        Assert.Contains(
            "confirm that exact conversation/tab header is open in the main view",
            input[0].GetProperty("text").GetString()!,
            StringComparison.Ordinal);

        var allLogs = string.Join("\n", log.Lines);
        Assert.DoesNotContain("decision-secret-key", allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(before), allLogs, StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String(after), allLogs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_ValidPng_EncodesMediumJpegEvidence()
    {
        const string validPng =
            "iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAAcSURBVDhPY/hPIWBAFyAVjBowagAIjBowGAwAAF14/C6S1TgxAAAAAElFTkSuQmCC";
        var png = Convert.FromBase64String(validPng);
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var judgment = await client.VerifyGoalAsync(
            "Save the note",
            png,
            [1, 2, 3],
            null,
            CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var input = document.RootElement.GetProperty("input");
        var before = input[1];
        Assert.Equal("image/jpeg", before.GetProperty("mime_type").GetString());
        Assert.Equal("medium", before.GetProperty("resolution").GetString());
        var encoded = Convert.FromBase64String(before.GetProperty("data").GetString()!);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, encoded[..3]);
        // Undecodable synthetic bytes keep the PNG fallback.
        var after = input[3];
        Assert.Equal("image/png", after.GetProperty("mime_type").GetString());
        Assert.Equal(Convert.ToBase64String(new byte[] { 1, 2, 3 }), after.GetProperty("data").GetString());
    }

    [Fact]
    public async Task VerifyGoalAsync_BelowThreshold_ReportsNotAchieved()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.2,"confidence":0.7}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var judgment = await client.VerifyGoalAsync("Save the note", [1], [2], null, CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        Assert.False(judgment.Achieved);
        Assert.Equal(0.2, judgment.Probability, 3);
    }

    [Fact]
    public void AchievedThreshold_IsCalibratedAt052()
    {
        Assert.Equal(0.52, GeminiDecisionClient.AchievedThreshold);
    }

    [Theory]
    [InlineData(0.52, true)]
    [InlineData(0.519, false)]
    [InlineData(0.65, true)]
    public async Task VerifyGoalAsync_UsesCalibratedThreshold(double noul, bool expectedAchieved)
    {
        var payload = JsonSerializer.Serialize(new
        {
            answers = new
            {
                goal_achieved = new
                {
                    noul
                }
            }
        });
        var transport = new RecordingTransport(payload);
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var judgment = await client.VerifyGoalAsync(
            "Type a complete sentence.",
            [1],
            [2],
            null,
            CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        Assert.Equal(expectedAchieved, judgment.Achieved);
        Assert.Equal(noul, judgment.Probability, 3);
    }

    [Fact]
    public async Task VerifyGoalAsync_PromptHasWritingCutoffGuard()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.8}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync("Type a paragraph", [1], [2], null, CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var prompt = document.RootElement.GetProperty("input")[0].GetProperty("text").GetString();
        Assert.Contains(
            "For writing/typing tasks, verify the text forms a complete thought ending in punctuation (. ! ?) rather than trailing off mid-sentence onto blank space",
            prompt!,
            StringComparison.Ordinal);
        // Zoomed or scrolled Word documents must not be rejected just because
        // lines are clipped at the window margin.
        Assert.Contains(
            "do NOT reject simply because a zoomed or scrolled window clips lines near the window margin",
            prompt!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_PromptHasChatSubmissionGuidance()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync(
            "send the message in chat and tell me the reply",
            [1],
            [2],
            null,
            CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var prompt = document.RootElement
            .GetProperty("input")[0]
            .GetProperty("text")
            .GetString();
        Assert.Contains(
            "On chat/AI-chat sites like duck.ai, ChatGPT, Copilot, Slido, WhatsApp, pressing Enter/Send clears the input box and moves the message to the thread; a cleared box with the message in the thread IS submitted.",
            prompt!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_PromptRequiresRequestedSubpageOrSection()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync(
            "open the tax portal and go to payment history",
            [1],
            [2],
            null,
            CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var prompt = document.RootElement
            .GetProperty("input")[0]
            .GetProperty("text")
            .GetString();
        Assert.Contains("specific subpage, section, portal tab, or follow-up action", prompt!, StringComparison.Ordinal);
        Assert.Contains("do NOT mark achieved if only a homepage, login screen, search results page", prompt!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_PromptIsSnipAndAnswerOnly_WithoutHistoryOrUiaReferences()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync(
            "Click the submit button and tell me the confirmation number.",
            [1, 2],
            [3, 4],
            ["click_element uia-153", "type_text in notepad.exe: \"uia-777\""],
            CancellationToken.None,
            "Your confirmation number is 42.");

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var input = document.RootElement.GetProperty("input");
        var prompt = input[0].GetProperty("text").GetString()!;
        Assert.Contains(
            "User goal: Click the submit button and tell me the confirmation number.",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "Assistant answer delivered to user: \"Your confirmation number is 42.\"",
            prompt,
            StringComparison.Ordinal);
        Assert.DoesNotContain("Completed steps", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("uia-153", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("uia-777", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("click_element", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("UIA", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            2,
            input.EnumerateArray().Count(part =>
                part.GetProperty("type").GetString() == "image"));
    }

    [Fact]
    public async Task VerifyGoalAsync_WithAssistantAnswer_IncludesDeliveredAnswerAndReadTellGuidance()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync(
            "read the page and tell me the heading",
            [1, 2],
            [3, 4],
            ["click_element btn-heading"],
            CancellationToken.None,
            "The heading says: Welcome to SplashDown.");

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var prompt = document.RootElement
            .GetProperty("input")[0]
            .GetProperty("text")
            .GetString();
        Assert.Contains(
            "Assistant answer delivered to user: \"The heading says: Welcome to SplashDown.\"",
            prompt!,
            StringComparison.Ordinal);
        Assert.Contains(
            "For read, tell, or summarize goals, verify that the assistant answer matches the content visibly shown on the AFTER screenshot",
            prompt!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_WithoutAssistantAnswer_OmitsDeliveredAnswerLine()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync(
            "read the page and tell me the heading",
            [1, 2],
            [3, 4],
            null,
            CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var prompt = document.RootElement
            .GetProperty("input")[0]
            .GetProperty("text")
            .GetString();
        Assert.DoesNotContain(
            "Assistant answer delivered to user:",
            prompt!,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_WithMilestoneFrames_IncludesEarlierWindowEvidenceAndMultiAppGuidance()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.8}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        await client.VerifyGoalAsync(
            "Write the paragraph in Word and stop the timer",
            [1, 2],
            [3, 4],
            ["type_text in WINWORD.EXE: \"hello\" (verified)"],
            [
                new JudgeEvidenceFrame("WINWORD.EXE", [9, 9]),
                new JudgeEvidenceFrame("msedge.exe", [8, 8]),
                new JudgeEvidenceFrame("Clock", [7, 7])
            ],
            CancellationToken.None);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var input = document.RootElement.GetProperty("input");

        // BEFORE + at most two EARLIER WINDOW frames + AFTER.
        Assert.Equal(
            4,
            input.EnumerateArray().Count(part =>
                part.GetProperty("type").GetString() == "image"));

        var texts = input.EnumerateArray()
            .Where(part => part.GetProperty("type").GetString() == "text")
            .Select(part => part.GetProperty("text").GetString()!)
            .ToList();
        Assert.Contains("EARLIER WINDOW (WINWORD.EXE):", texts);
        Assert.Contains("EARLIER WINDOW (msedge.exe):", texts);
        Assert.DoesNotContain("EARLIER WINDOW (Clock):", texts);

        var prompt = texts[0];
        Assert.Contains(
            "For multi-app tasks, earlier steps may have occurred in other windows now hidden behind the final window",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "Do NOT reject just because an earlier app like Word is now behind the final window",
            prompt,
            StringComparison.Ordinal);
        Assert.Contains(
            "a stopwatch/timer showing non-zero elapsed time (> 00:00) with a Start/Resume button visible IS stopped/paused",
            prompt,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyGoalAsync_Primary404_FallsBackToDecision1()
    {
        var transport = new SequenceTransport(
            _ => Task.FromException<string>(
                new CloudPlannerHttpException(404, "Model not found.")),
            _ => Task.FromResult(
                """{"answers":{"goal_achieved":{"noul":0.9,"reason":"Done."}}}"""));

        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));
        var judgment = await client.VerifyGoalAsync("Save the note", [1], [2], null, CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        Assert.True(judgment.Achieved);
        Assert.Equal(2, transport.Requests.Count);

        using var first = JsonDocument.Parse(transport.Requests[0].Body!);
        using var second = JsonDocument.Parse(transport.Requests[1].Body!);
        Assert.Equal("gemini-decision-2", first.RootElement.GetProperty("model").GetString());
        Assert.Equal("gemini-decision-1", second.RootElement.GetProperty("model").GetString());
        Assert.Equal("decision-key", transport.Requests[1].Headers["x-goog-api-key"]);
    }

    [Fact]
    public async Task VerifyGoalAsync_MissingKey_ReturnsNotEvaluatedWithoutTransportCall()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9}}}""");
        var log = new RecordingRunLog();
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("   "), log);

        var judgment = await client.VerifyGoalAsync("Save the note", [1], [2], null, CancellationToken.None);

        Assert.False(judgment.WasEvaluated);
        Assert.False(judgment.Achieved);
        Assert.Equal(0, transport.CallCount);
        Assert.Contains(log.Lines, line => line.Contains("missing-key", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerifyGoalAsync_TransportFailure_ReturnsNotEvaluated()
    {
        var transport = new RecordingTransport(new HttpRequestException("offline"));
        var log = new RecordingRunLog();
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"), log);

        var judgment = await client.VerifyGoalAsync("Save the note", [1], [2], null, CancellationToken.None);

        Assert.False(judgment.WasEvaluated);
        Assert.Equal(1, transport.CallCount);
        Assert.Contains(
            log.Lines,
            line => line.Contains("phase=verify-goal", StringComparison.Ordinal) &&
                    line.Contains("exception", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"answers":{}}""")]
    [InlineData("""{"answers":{"goal_achieved":{"noul":"NaN"}}}""")]
    [InlineData("""{"answers":{"goal_achieved":{"noul":true}}}""")]
    public async Task VerifyGoalAsync_MalformedResponse_ReturnsNotEvaluated(string response)
    {
        var transport = new RecordingTransport(response);
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var judgment = await client.VerifyGoalAsync("Save the note", [1], [2], null, CancellationToken.None);

        Assert.False(judgment.WasEvaluated);
    }

    [Fact]
    public async Task VerifyGoalAsync_EmptyBeforeAndAfterImages_OmitImageParts()
    {
        var transport = new RecordingTransport(
            """{"answers":{"goal_achieved":{"noul":0.9,"reason":"No visual evidence needed."}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var judgment = await client.VerifyGoalAsync(
            "what is a blackbody",
            Array.Empty<byte>(),
            Array.Empty<byte>(),
            null,
            CancellationToken.None);

        Assert.True(judgment.WasEvaluated);
        Assert.True(judgment.Achieved);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var input = document.RootElement.GetProperty("input");
        // Only text parts (prompt + AFTER label); no image parts for empty before/after.
        Assert.Equal(2, input.GetArrayLength());
        Assert.Equal("text", input[0].GetProperty("type").GetString());
        Assert.Equal("text", input[1].GetProperty("type").GetString());
        Assert.Equal("AFTER screenshot:", input[1].GetProperty("text").GetString());
        Assert.DoesNotContain("\"type\":\"image\"", transport.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClassifyDifficultyAsync_SendsChoiceQuestion_AndParsesHard()
    {
        var transport = new RecordingTransport(
            """{"answers":{"task_difficulty":{"choice":"Hard"}}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var difficulty = await client.ClassifyDifficultyAsync(
            "Send the invoice",
            new byte[] { 1, 2, 3 },
            CancellationToken.None);

        Assert.Equal(TaskDifficulty.Hard, difficulty);

        using var document = JsonDocument.Parse(transport.LastRequestBody!);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("input").GetArrayLength());
        var question = root.GetProperty("questions").GetProperty("task_difficulty");
        Assert.Equal("choice", question.GetProperty("type").GetString());
        var criteria = question.GetProperty("criteria");
        Assert.Equal(
            "One obvious control or short direct action.",
            criteria.GetProperty("Simple").GetString());
        Assert.Equal(
            "Multi-step workflow, ambiguity, scrolling, or composed input.",
            criteria.GetProperty("Hard").GetString());
        Assert.False(question.TryGetProperty("choices", out _));
        Assert.DoesNotContain("\"choices\"", transport.LastRequestBody!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClassifyDifficultyAsync_MissingAnswer_DefaultsToSimple()
    {
        var transport = new RecordingTransport("""{"answers":{}}""");
        var client = new GeminiDecisionClient(transport, new FakeSecretStore("decision-key"));

        var difficulty = await client.ClassifyDifficultyAsync(
            "Send the invoice",
            new byte[] { 1, 2, 3 },
            CancellationToken.None);

        Assert.Equal(TaskDifficulty.Simple, difficulty);
    }
}
