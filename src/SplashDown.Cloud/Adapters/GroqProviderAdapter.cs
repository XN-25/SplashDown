using System.Globalization;
using System.Text;
using SplashDown.Core.Interfaces;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Direct Groq adapter (OpenAI-compatible endpoint). <c>qwen/qwen3.8-27b</c>
/// is the Groq default and supports vision (one screenshot, reasoning_effort
/// none by default and low on retries); <c>openai/gpt-oss-120b</c> remains
/// strictly text-only.
/// </summary>
public sealed class GroqProviderAdapter : OpenAiCompatibleAdapterBase
{
    private const string QwenVisionModel = "qwen/qwen3.8-27b";
    private const string TextOnlyModel = "openai/gpt-oss-120b";

    // Compact Groq planner prompt (~1.5k chars vs ~4.5k for Gemini) keeps the
    // same behavioral rules while cutting request input tokens.
    private const string CompactSystemInstructions =
        "You are SplashDown, Windows agent. Use goal, history, map " +
        "(id|name|type|box), screenshot [tag]: return 1-5 intents; " +
        "never repeat done; batch only low-risk steps (fresh screenshot each). " +
        "Actionable goal: >=1 intent, not empty. Achieved/unable: short answer, intents [] (Judge verifies). " +
        "Intent {actionType,target,parameters?}; target MUST be map Id, not [tag]; " +
        "click_coords normalized 0..1 if Id fails/repeats. " +
        "Allowed actionType values: click_element(target),click_coords(x,y),type_text(target?,text,replace?)," +
        "key_combo(keys),scroll(dir,amount?,x?,y?),launch_app(app),open_url(url),open_file(path)," +
        "focus_window(app),system_power(lock|sleep|restart|shutdown). No shell commands/text. " +
        "Read/summarize/screen Q: concise answer, intents []; no search/click unless asked. " +
        "Greeting/knowledge: answer directly, intents []; NEVER click search bar/navigate away/click/type greetings in chat. " +
        "Web search: ALWAYS open_url direct URL (e.g. \"https://www.bing.com/search?q=greenwashing\", " +
        "+/%20 spaces), not browser/search bar; type in on-page box only if asked. " +
        "NEVER click/type an AI chat box (DeepSeek/ChatGPT/Copilot/Claude/Gemini/Perplexity/duck.ai) " +
        "unless asked or redirect there. Search URLs: max 2 opens/8s, then read/scroll/click result. " +
        "Quiz/test/exam end/submit (End Quiz,End Test,End Exam,Finish Attempt,Submit Quiz/Test/Exam) " +
        "needs confirmation; never click unless asked. " +
        "When what you are looking for is not immediately visible, strongly prefer using Ctrl+F on websites and documents to find it instantly, or use the site's or app's built-in search bar or scroll down to bring it into view. If an in-page or in-app search keyword yields no matches, try alternative keywords or synonyms (for in-page Ctrl+F and in-app search bars only, never browser address-bar search) to locate the target. " +
        "Modal/menu first: if a blocking popup or error dialog (OK/Cancel) or an open dropdown/file menu is visible, click its button or press esc to clear it before clicking tabs or editors underneath. " +
        "Browser select dropdowns: to pick an option from a webpage dropdown (ComboBox / select element) when popup items aren't clickable tags, NEVER click options inside the floating popup list — focus changes auto-close it before clicks land. Instead pass the select tag directly to type(tag=..., text=\"exact option text\") (or click the dropdown once and use down + enter), then inspect the updated screenshot to verify the option is selected before clicking Submit. " +
        "Replace shortcut: in Notepad and editors, use ctrl+h for Find &amp; Replace (never ctrl+r).";

    private readonly string _model;

    public GroqProviderAdapter(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
        : base(
            "groq",
            CapabilitiesFor(ResolveEndpoint(endpoint).Model),
            transport,
            ResolveEndpoint(endpoint),
            secretStore,
            runLog)
    {
        _model = ResolveEndpoint(endpoint).Model;
    }

    private static ProviderEndpoint ResolveEndpoint(ProviderEndpoint? endpoint)
    {
        return endpoint ?? ProviderConfig.Default.Get("groq");
    }

    private bool IsQwen => string.Equals(_model, QwenVisionModel, StringComparison.OrdinalIgnoreCase);

    protected override int MaxScreenshots => IsQwen ? 1 : base.MaxScreenshots;

    protected override string AdapterSystemInstructions => CompactSystemInstructions;

    protected override string BuildAdapterUserText(PlannerRequest request)
    {
        var maxElements = IsQwen ? 20 : 40;
        var elements = SelectGroundingElements(
            request,
            maxElements,
            maxNameLength: 35,
            collapseWhitespace: true,
            normalizedDecimals: 2);

        var builder = new StringBuilder();
        builder.Append("User goal: ").Append(request.UserCommand).Append('\n');
        builder.Append("Completed steps: ");
        if (request.History is { Count: > 0 })
        {
            builder.Append(string.Join("; ", request.History.TakeLast(8)));
        }
        else
        {
            builder.Append("(none)");
        }

        builder.Append('\n');
        builder.Append("UI element map: id|name|controlType|x,y,w,h");
        foreach (var element in elements)
        {
            builder
                .Append('\n')
                .Append(element.Element.Id)
                .Append('|')
                .Append(element.Name)
                .Append('|')
                .Append(element.Element.ControlType)
                .Append('|')
                .Append(FormatBound(element.X))
                .Append(',')
                .Append(FormatBound(element.Y))
                .Append(',')
                .Append(FormatBound(element.Width))
                .Append(',')
                .Append(FormatBound(element.Height));
        }

        return builder.ToString();
    }

    private static string FormatBound(double value)
    {
        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    protected override void AddExtraRequestFields(
        IDictionary<string, object> body,
        PlannerRequest request)
    {
        // Groq rejects tools/tool_choice combined with json_schema
        // response_format ("json mode cannot be combined with tool/function
        // calling"); send pure structured output instead.
        body.Remove("tools");
        body.Remove("tool_choice");
        if (IsQwen)
        {
            body["max_tokens"] = 512;
            body["reasoning_effort"] = request.EnableThinking ? "low" : "none";
        }
        else
        {
            // gpt-oss-120b: avoid burning all tokens in default "medium"
            // reasoning and emitting empty "" JSON (json_validate_failed).
            body["max_tokens"] = 850;
            body["reasoning_effort"] = "low";
        }
    }

    private static ProviderCapabilities CapabilitiesFor(string? model)
    {
        var supportsImages =
            !string.Equals(model, TextOnlyModel, StringComparison.OrdinalIgnoreCase);
        return new ProviderCapabilities(
            SupportsImages: supportsImages,
            SupportsVideo: false,
            SupportsLiveAudio: false,
            SupportsStructuredOutput: true,
            SupportsToolCalling: true);
    }
}
