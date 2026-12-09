// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Stride.Tests.ScreenshotComparator;

/// <summary>
/// Asks Claude vision, with the baseline(s) + capture, "is this the same scene?".
/// Used as a second-opinion fallback when LPIPS is over threshold but the test opted into
/// <c>claudeFallback</c>. When more than one baseline is provided they're framed as the
/// acceptable variance range for the frame. An API key (see <see cref="ApiKey"/>) is required; if missing,
/// the fallback fails closed (returns Pass=false) so the regression sticks.
/// </summary>
/// <remarks>
/// Claude Haiku answers first; Claude Sonnet decides only the frames Haiku doesn't pass. Haiku is much cheaper,
/// and nearly every frame that gets here is a pass.
/// </remarks>
public static class ClaudeVisionFallback
{
    private static readonly (string Id, string Name) FirstModel = ("claude-haiku-5-5", "Haiku 5.5");
    private static readonly (string Id, string Name) SecondModel = ("claude-sonnet-5-5", "Sonnet 5.5");
    private const string Endpoint = "https://api.anthropic.com/v1/messages";
    private const string ApiVersion = "2023-06-01";

    private static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };

    // The differences come first so the model writes them down before it decides.
    private static readonly object AnswerSchema = new
    {
        type = "object",
        properties = new
        {
            differences = new { type = "array", items = new { type = "string" } },
            verdict = new { type = "string", @enum = new[] { "YES", "NO" } },
            reason = new { type = "string" },
        },
        required = new[] { "differences", "verdict", "reason" },
        additionalProperties = false,
    };

    public readonly record struct Verdict(bool Pass, string Reason);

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

    /// <summary>Single-baseline overload — back-compat shim around the multi-baseline form.</summary>
    public static Verdict Compare(string baselinePath, string capturePath, ComparisonPrompt prompt)
        => Compare(new[] { baselinePath }, capturePath, prompt);

    public static Verdict Compare(IReadOnlyList<string> baselinePaths, string capturePath, ComparisonPrompt prompt)
    {
        var apiKey = ApiKey;
        if (string.IsNullOrEmpty(apiKey))
            return new Verdict(false, $"{ApiKeyVariables} not set");
        if (baselinePaths.Count == 0)
            return new Verdict(false, "no baselines provided");

        var captureB64 = Convert.ToBase64String(File.ReadAllBytes(capturePath));
        var promptText = prompt.Build(baselinePaths.Count);

        var content = new List<object>();
        for (var i = 0; i < baselinePaths.Count; i++)
        {
            var label = baselinePaths.Count == 1 ? "BASELINE:" : $"BASELINE {i + 1} of {baselinePaths.Count}:";
            var b64 = Convert.ToBase64String(File.ReadAllBytes(baselinePaths[i]));
            content.Add(new { type = "text", text = label });
            content.Add(new { type = "image", source = new { type = "base64", media_type = "image/png", data = b64 } });
        }
        content.Add(new { type = "text", text = "CAPTURE:" });
        content.Add(new { type = "image", source = new { type = "base64", media_type = "image/png", data = captureB64 } });
        content.Add(new { type = "text", text = promptText });

        var first = Ask(FirstModel.Id, content, apiKey);
        if (first.Pass)
            return first with { Reason = $"{first.Reason} ({FirstModel.Name})" };
        var second = Ask(SecondModel.Id, content, apiKey);
        return second with { Reason = $"{second.Reason} ({SecondModel.Name}; {FirstModel.Name}: {first.Reason})" };
    }

    private static Verdict Ask(string model, List<object> content, string apiKey)
    {
        var body = JsonSerializer.Serialize(new
        {
            model,
            // Room for the model's thinking (counted here) and a few lines of reasoning before the verdict
            max_tokens = 4000,
            output_config = new { effort = "medium", format = new { type = "json_schema", schema = AnswerSchema } },
            messages = new[]
            {
                new { role = "user", content = content.ToArray() },
            },
        });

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
                        return new Verdict(verdict == "YES", $"{verdict}: {reason}");
                    }
                    catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
                    {
                        return new Verdict(false, $"no verdict (stop reason {doc.RootElement.GetProperty("stop_reason")}): {Truncate(text.Trim(), 300)}");
                    }
                }

                var code = (int)resp.StatusCode;
                var transient = code == 429 || code == 529 || (code >= 500 && code < 600);
                if (!transient)
                    return new Verdict(false, $"claude api error (status {code}): {Truncate(respBody, 200)}");

                lastTransient = $"status {code}: {Truncate(respBody, 150)}";
                if (attempt == maxAttempts)
                    return new Verdict(false, $"claude api unavailable after {maxAttempts} attempts (transient — likely Anthropic overload, retry the run): {lastTransient}");
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException)
            {
                lastTransient = $"network: {ex.Message}";
                if (attempt == maxAttempts)
                    return new Verdict(false, $"claude api unavailable after {maxAttempts} attempts (transient — retry the run): {lastTransient}");
            }
            catch (Exception ex)
            {
                return new Verdict(false, $"claude error: {ex.Message}");
            }

            // Exponential backoff: 2s after attempt 1, 4s after attempt 2.
            Thread.Sleep(TimeSpan.FromSeconds(1 << attempt));
        }

        // Unreachable — every loop path returns or backs off.
        return new Verdict(false, $"claude api unavailable: {lastTransient}");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
}
