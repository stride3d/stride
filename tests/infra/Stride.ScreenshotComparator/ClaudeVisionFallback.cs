// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Stride.Tests.ScreenshotComparator;

/// <summary>
/// Asks Claude vision about a picture that differs from its baseline(s), when the test opted into
/// <c>claudeFallback</c>: "is this the same scene?" for the samples (<see cref="Compare"/>), and
/// <see cref="EditorPictureJudge"/> for the editor. An API key (see <see cref="ApiKey"/>) is required; if missing,
/// the fallback fails closed (returns Pass=false) so the regression sticks.
/// </summary>
/// <remarks>
/// When <see cref="UsageFileVariable"/> names a file, each call appends its model, tokens and estimated cost there, for
/// the CI summary.
/// </remarks>
public static class ClaudeVisionFallback
{
    // Prices in dollars per million input and output tokens, for the estimated cost
    private static readonly Model Haiku = new("claude-haiku-5-5", "Haiku 5.5", 0.10m, 0.50m);
    internal static readonly Model Sonnet = new("claude-sonnet-5-6", "Sonnet 5.6", 2m, 10m);
    private const string Endpoint = "https://api.anthropic.com/v1/messages";
    private const string ApiVersion = "2023-06-01";

    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private static readonly JsonSerializerOptions RequestOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static readonly object AnswerSchema = CreateAnswerSchema("YES", "NO");

    private static readonly object usageFileLock = new();

    public readonly record struct Verdict(bool Pass, string Reason);

    /// <summary>The answer of a model, or why there is none.</summary>
    internal readonly record struct Answer(string? Verdict, string Reason)
    {
        public override string ToString() => Verdict is null ? Reason : $"{Verdict}: {Reason}";
    }

    internal sealed record Model(string Id, string Name, decimal InputPrice, decimal OutputPrice);

    /// <summary>The differences come first, so the model writes them down before it decides.</summary>
    internal static object CreateAnswerSchema(params string[] verdicts) => new
    {
        type = "object",
        properties = new
        {
            differences = new { type = "array", items = new { type = "string" } },
            verdict = new { type = "string", @enum = verdicts },
            reason = new { type = "string" },
        },
        required = new[] { "differences", "verdict", "reason" },
        additionalProperties = false,
    };

    /// <summary>The environment variable naming the file each call appends its usage to: model, input and output tokens, estimated dollars, tab-separated.</summary>
    public const string UsageFileVariable = "STRIDE_VISION_USAGE_FILE";

    /// <summary>The environment variables <see cref="ApiKey"/> reads, for messages.</summary>
    public const string ApiKeyVariables = "STRIDE_ANTHROPIC_API_KEY or ANTHROPIC_API_KEY";

    /// <summary>
    /// The API key: STRIDE_ANTHROPIC_API_KEY, else ANTHROPIC_API_KEY. The Stride-specific name lets a
    /// developer keep the key out of ANTHROPIC_API_KEY, which other tools (Claude Code among them) pick
    /// up and bill; CI sets the standard name.
    /// </summary>
    public static string? ApiKey
    {
        get
        {
            var key = Environment.GetEnvironmentVariable("STRIDE_ANTHROPIC_API_KEY");
            return string.IsNullOrEmpty(key) ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") : key;
        }
    }

    /// <summary>
    /// Compares a sample's capture with its baselines; more than one is framed as the acceptable variance range for the frame.
    /// Claude Haiku answers first; Claude Sonnet decides only the frames Haiku doesn't pass. Haiku is much cheaper, and nearly
    /// every frame that gets here is a pass.
    /// </summary>
    public static Verdict Compare(IReadOnlyList<string> baselinePaths, string capturePath, GameplayComparisonPrompt prompt)
    {
        var apiKey = ApiKey;
        if (string.IsNullOrEmpty(apiKey))
            return new Verdict(false, $"{ApiKeyVariables} not set");
        if (baselinePaths.Count == 0)
            return new Verdict(false, "no baselines provided");

        var content = new List<object>();
        for (var i = 0; i < baselinePaths.Count; i++)
        {
            var label = baselinePaths.Count == 1 ? "BASELINE:" : $"BASELINE {i + 1} of {baselinePaths.Count}:";
            content.Add(Text(label));
            content.Add(Png(File.ReadAllBytes(baselinePaths[i])));
        }
        content.Add(Text("CAPTURE:"));
        content.Add(Png(File.ReadAllBytes(capturePath)));
        content.Add(Text(prompt.Build(baselinePaths.Count)));

        var first = Ask(Haiku, content, AnswerSchema, apiKey);
        if (first.Verdict == "YES")
            return new Verdict(true, $"{first} ({Haiku.Name})");
        var second = Ask(Sonnet, content, AnswerSchema, apiKey);
        return new Verdict(second.Verdict == "YES", $"{second} ({Sonnet.Name}; {Haiku.Name}: {first})");
    }

    internal static object Text(string text) => new { type = "text", text };

    internal static object Png(byte[] picture)
        => new { type = "image", source = new { type = "base64", media_type = "image/png", data = Convert.ToBase64String(picture) } };

    /// <summary>Asks a model one question, whose answer follows <paramref name="schema"/> (see <see cref="CreateAnswerSchema"/>).</summary>
    internal static Answer Ask(Model model, List<object> content, object schema, string apiKey, string? system = null)
    {
        var body = JsonSerializer.Serialize(new
        {
            model = model.Id,
            // Room for the model's thinking (counted here) and a few lines of reasoning before the verdict
            max_tokens = 4000,
            output_config = new { effort = "medium", format = new { type = "json_schema", schema } },
            system,
            messages = new[]
            {
                new { role = "user", content = content.ToArray() },
            },
        }, RequestOptions);

        // Retry transient failures (429/529/5xx, network) so brief Anthropic overload doesn't
        // surface as a fake "drift" regression. Backoff 2s, 4s between attempts. Non-transient
        // statuses (400/401/403) fail fast — retrying won't help.
        const int maxAttempts = 3;
        string lastTransient = "";
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                };
                req.Headers.Add("x-api-key", apiKey);
                req.Headers.Add("anthropic-version", ApiVersion);

                using var resp = http.Send(req);
                var respBody = resp.Content.ReadAsStringAsync().Result;

                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(respBody);
                    RecordUsage(model, doc.RootElement);
                    // The answer never matched the schema: its content can't be used, but asking again can succeed
                    if (doc.RootElement.GetProperty("stop_reason").GetString() == "schema_enforcement_failed")
                    {
                        if (attempt == maxAttempts)
                            return new Answer(null, $"no verdict after {maxAttempts} attempts (stop reason schema_enforcement_failed)");
                        continue;
                    }
                    // Response shape: { content: [..., { type: "text", text: <JSON of AnswerSchema> }] },
                    // other block types (e.g. thinking) are skipped
                    var text = string.Join("", doc.RootElement.GetProperty("content").EnumerateArray()
                        .Where(block => block.GetProperty("type").GetString() == "text")
                        .Select(block => block.GetProperty("text").GetString()));
                    // Without a readable verdict (a refusal, or cut at max_tokens), the comparison fails
                    try
                    {
                        using var answer = JsonDocument.Parse(text);
                        var verdict = answer.RootElement.GetProperty("verdict").GetString();
                        var reason = answer.RootElement.GetProperty("reason").GetString();
                        return new Answer(verdict, reason ?? "");
                    }
                    catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
                    {
                        return new Answer(null, $"no verdict (stop reason {doc.RootElement.GetProperty("stop_reason")}): {Truncate(text.Trim(), 300)}");
                    }
                }

                var code = (int)resp.StatusCode;
                var transient = code == 429 || code == 529 || (code >= 500 && code < 600);
                if (!transient)
                    return new Answer(null, $"claude api error (status {code}): {Truncate(respBody, 200)}");

                lastTransient = $"status {code}: {Truncate(respBody, 150)}";
                if (attempt == maxAttempts)
                    return new Answer(null, $"claude api unavailable after {maxAttempts} attempts (transient — likely Anthropic overload, retry the run): {lastTransient}");
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
            {
                lastTransient = $"network: {ex.Message}";
                if (attempt == maxAttempts)
                    return new Answer(null, $"claude api unavailable after {maxAttempts} attempts (transient — retry the run): {lastTransient}");
            }
            catch (Exception ex)
            {
                return new Answer(null, $"claude error: {ex.Message}");
            }

            // Exponential backoff: 2s after attempt 1, 4s after attempt 2.
            Thread.Sleep(TimeSpan.FromSeconds(1 << attempt));
        }

        // Unreachable — every loop path returns or backs off.
        return new Answer(null, $"claude api unavailable: {lastTransient}");
    }

    private static void RecordUsage(Model model, JsonElement response)
    {
        var path = Environment.GetEnvironmentVariable(UsageFileVariable);
        if (string.IsNullOrEmpty(path) || !response.TryGetProperty("usage", out var usage))
            return;
        var input = usage.GetProperty("input_tokens").GetInt64();
        var output = usage.GetProperty("output_tokens").GetInt64();
        var cost = (input * model.InputPrice + output * model.OutputPrice) / 1_000_000m;
        // Vision checks run in parallel; the usage is only for the summary, so a file error doesn't fail the check
        lock (usageFileLock)
        {
            try
            {
                File.AppendAllText(path, FormattableString.Invariant($"{model.Name}\t{input}\t{output}\t{cost:F6}\n"));
            }
            catch (IOException)
            {
            }
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
}
