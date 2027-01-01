using System.Text;
using System.Text.Json;
using SplashDown.Core.Interfaces;
using SplashDown.Core.Models;

namespace SplashDown.Cloud.Adapters;

/// <summary>
/// Groq gpt-oss-120b non-visual file/folder/plain-text planner client.
/// Sends text-only OpenAI chat completions with strict json_schema response.
/// </summary>
public sealed class GroqFileAgentClient : IFileAgentPlanner
{
    public const string ModelId = "openai/gpt-oss-120b";
    public const string DefaultHost = "api.groq.com";
    public const int MaxTokens = 850;
    public const int TimeoutSeconds = 18;

    private const string SystemPrompt =
        "You are a file/folder/plain-text specialist. Given a task and directory " +
        "listings, plan operations. Ops: list_dir, read_text, create_folder, move, " +
        "rename, write_text, replace_text, open_path. " +
        "list_dir lists folders+files (size, modified) inside path (max 150). " +
        "read_text reads UTF-8 plain text (.txt,.md,.csv,.json,.log,.xml,.yaml,.yml,.ini,.html,.htm,.css) capped 16384 chars. " +
        "create_folder creates directory (idempotent). " +
        "move moves exact file/folder or single-folder filename wildcard (* or ? in filename only, e.g. report_* or notes*). " +
        "rename renames file/folder at path to new_name (no path separators). " +
        "write_text writes UTF-8 (no BOM) text to path (creates parent folder). " +
        "replace_text reads path, replaces find with replace, writes to destination if non-empty else back to path. " +
        "open_path opens existing file/folder via shell. " +
        "Batch all obvious operations when listings are shown. Use \"\"/false for unused fields. " +
        "Set done=true when complete. " +
        "When the user asks to save/write to a specific target file (e.g. 'Save the result as ...'), " +
        "set \"overwrite\": true on replace_text/write_text. " +
        "JSON: {done, summary, operations:[{op,path,destination,new_name,find,replace,content,overwrite}]}.";

    private readonly ICloudTransport _transport;
    private readonly ISecretStore? _secretStore;
    private readonly ProviderEndpoint _endpoint;
    private readonly IRunLogSink? _runLog;

    public GroqFileAgentClient(
        ICloudTransport transport,
        ProviderEndpoint? endpoint = null,
        ISecretStore? secretStore = null,
        IRunLogSink? runLog = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _secretStore = secretStore;
        _endpoint = endpoint ?? ProviderConfig.Default.Get("groq");
        _runLog = runLog;
    }

    public async Task<FileAgentPlan?> PlanAsync(
        string task,
        string context,
        CancellationToken ct)
    {
        string? apiKey;
        try { apiKey = _secretStore?.GetApiKey(); }
        catch { return null; }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return null;
        }

        var model = string.IsNullOrWhiteSpace(_endpoint.Model) ? ModelId : _endpoint.Model;
        var endpoint = new Uri($"{_endpoint.BaseUrl.TrimEnd('/')}/chat/completions");

        var requestBody = SafeJson.Serialize(new
        {
            model = model,
            temperature = 0,
            max_tokens = MaxTokens,
            reasoning_effort = "low",
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = "file_agent_plan",
                    strict = true,
                    schema = new
                    {
                        type = "object",
                        additionalProperties = false,
                        required = new[] { "done", "summary", "operations" },
                        properties = new
                        {
                            done = new { type = "boolean" },
                            summary = new { type = "string" },
                            operations = new
                            {
                                type = "array",
                                maxItems = 12,
                                items = new
                                {
                                    type = "object",
                                    additionalProperties = false,
                                    required = new[] { "op", "path", "destination", "new_name", "find", "replace", "content", "overwrite" },
                                    properties = new
                                    {
                                        op = new { type = "string" },
                                        path = new { type = "string" },
                                        destination = new { type = "string" },
                                        new_name = new { type = "string" },
                                        find = new { type = "string" },
                                        replace = new { type = "string" },
                                        content = new { type = "string" },
                                        overwrite = new { type = "boolean" }
                                    }
                                }
                            }
                        }
                    }
                }
            },
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = $"{task}\n\n{context}" }
            }
        });

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {apiKey.Trim()}"
        };

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            var responseText = await _transport.SendAsync(
                new ProviderHttpRequest("groq", endpoint, requestBody, headers),
                cts.Token).ConfigureAwait(false);
            return ParsePlan(responseText);
        }
        catch
        {
            return null;
        }
    }

    private static FileAgentPlan? ParsePlan(string? response)
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            string content = response;
            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (first.TryGetProperty("message", out var message) &&
                    message.TryGetProperty("content", out var contentProp))
                {
                    content = contentProp.GetString() ?? response;
                }
            }

            using var planDoc = JsonDocument.Parse(content);
            var planRoot = planDoc.RootElement;
            var done = planRoot.TryGetProperty("done", out var doneProp) && doneProp.GetBoolean();
            var summary = planRoot.TryGetProperty("summary", out var summaryProp)
                ? summaryProp.GetString() ?? string.Empty
                : string.Empty;

            var operations = new List<FileAgentOperation>();
            if (planRoot.TryGetProperty("operations", out var opsProp) &&
                opsProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var op in opsProp.EnumerateArray())
                {
                    operations.Add(new FileAgentOperation(
                        op.TryGetProperty("op", out var o) ? o.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("destination", out var d) ? d.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("new_name", out var n) ? n.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("find", out var f) ? f.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("replace", out var r) ? r.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("content", out var c) ? c.GetString() ?? string.Empty : string.Empty,
                        op.TryGetProperty("overwrite", out var ow) && ow.GetBoolean()));
                }
            }

            return new FileAgentPlan(done, summary, operations);
        }
        catch
        {
            return null;
        }
    }
}