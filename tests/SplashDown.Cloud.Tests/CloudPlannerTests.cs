using System.Text.Json;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Tests;

public class CloudPlannerTests
{
    [Fact]
    public async Task PlanAsync_ValidJson_ReturnsExpectedActionIntent()
    {
        var transport = new FakeCloudTransport(
            """{"actionType":"click_element","target":"btn-submit","parameters":{"reason":"user requested"}}""");
        var planner = new CloudPlanner(transport);

        var intent = await planner.PlanAsync("Click the submit button", CreateContext());

        Assert.Equal("click_element", intent.ActionType);
        Assert.Equal("btn-submit", intent.Target);
        Assert.Equal("user requested", intent.Parameters["reason"]);
    }

    [Fact]
    public async Task PlanAsync_MalformedJson_ReturnsNoop()
    {
        var transport = new FakeCloudTransport("this is not valid json");
        var planner = new CloudPlanner(transport);

        var intent = await planner.PlanAsync("Click the submit button", CreateContext());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(string.Empty, intent.Target);
        Assert.Empty(intent.Parameters);
    }

    [Fact]
    public async Task PlanAsync_TransportThrows_ReturnsNoopWithoutCrashing()
    {
        var transport = new FakeCloudTransport(new HttpRequestException("simulated transport failure"));
        var planner = new CloudPlanner(transport);

        var intent = await planner.PlanAsync("Click the submit button", CreateContext());

        Assert.Equal("noop", intent.ActionType);
        Assert.Equal(1, transport.CallCount);
    }

    [Theory]
    [InlineData("""{"actionType":"","target":"btn-submit","parameters":{}}""")]
    [InlineData("""{"actionType":"click_element","target":"999,250","parameters":{}}""")]
    [InlineData("""{"actionType":"click_element","target":"unknown-id","parameters":{}}""")]
    [InlineData("""{"actionType":"run_shell","target":"btn-submit","parameters":{"command":"dir"}}""")]
    public async Task PlanAsync_InvalidOrUnsafeIntent_ReturnsNoop(string response)
    {
        var transport = new FakeCloudTransport(response);
        var planner = new CloudPlanner(transport);

        var intent = await planner.PlanAsync("Do something on screen", CreateContext());

        Assert.Equal("noop", intent.ActionType);
    }

    [Fact]
    public async Task PlanAsync_RequestIncludesElementMapAndNoHardcodedKey()
    {
        var transport = new FakeCloudTransport(
            """{"actionType":"click_element","target":"btn-submit","parameters":{}}""");
        var planner = new CloudPlanner(transport);

        await planner.PlanAsync("Click the submit button", CreateContext());

        var requestBody = transport.LastRequestBody!;

        using var requestDocument = JsonDocument.Parse(requestBody);
        var root = requestDocument.RootElement;
        var instruction = root
            .GetProperty("systemInstruction")
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;
        var userText = root
            .GetProperty("contents")[0]
            .GetProperty("parts")[0]
            .GetProperty("text")
            .GetString()!;

        Assert.Contains("ONLY", instruction);
        Assert.Contains("element Id", instruction);
        Assert.Contains("Never return raw screen coordinates", instruction);
        Assert.Contains("Never return shell commands or shell text", instruction);

        Assert.Contains("Click the submit button", userText);
        Assert.Contains("\"id\":\"btn-submit\"", userText);
        Assert.Contains("\"name\":\"Submit\"", userText);
        Assert.Contains("\"controlType\":\"Button\"", userText);
        Assert.Contains("\"boundingBox\":{\"x\":10,\"y\":20,\"width\":100,\"height\":30}", userText);
        Assert.DoesNotContain("AIza", requestBody);
        Assert.DoesNotContain("test-only-secret-key", requestBody);
    }

    private static List<UIElement> CreateContext()
    {
        return
        [
            new UIElement
            {
                Id = "btn-submit",
                Name = "Submit",
                ControlType = "Button",
                BoundingBox = new BoundingBox { X = 10, Y = 20, Width = 100, Height = 30 }
            }
        ];
    }

    private sealed class FakeCloudTransport : ICloudTransport
    {
        private readonly string? _response;
        private readonly Exception? _exception;

        public FakeCloudTransport(string response)
        {
            _response = response;
        }

        public FakeCloudTransport(Exception exception)
        {
            _exception = exception;
        }

        public string? LastRequestBody { get; private set; }
        public int CallCount { get; private set; }

        public Task<string> SendAsync(string requestBody, CancellationToken ct)
        {
            LastRequestBody = requestBody;
            CallCount++;

            return _exception is not null
                ? Task.FromException<string>(_exception)
                : Task.FromResult(_response!);
        }
    }
}
