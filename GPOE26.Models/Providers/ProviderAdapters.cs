using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using GPOE26.Models.Contracts;

namespace GPOE26.Models.Providers;

/// <summary>
/// Adaptateur OpenAI-compatible (OpenRouter, OpenAI, Ollama / local).
/// </summary>
public sealed class OpenAiCompatibleProviderAdapter(HttpClient httpClient) : IProviderAdapter
{
    public ProviderKind Kind => ProviderKind.OpenAiCompatible;

    public async Task<ProviderCallResult> CompleteAsync(ProviderCallContext context, CancellationToken ct = default)
    {
        var endpoint = $"{context.BaseUrl.TrimEnd('/')}/chat/completions";
        using var req = BuildRequest(endpoint, context, stream: false);
        using var resp = await httpClient.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var safeDetail = SecretMasking.Redact(body, context.ApiKey);
            throw new ModelGatewayException(
                "provider_http_error",
                $"Le fournisseur '{context.ProviderCode}' a répondu HTTP {(int)resp.StatusCode}. {Truncate(safeDetail, 240)}",
                (int)resp.StatusCode is >= 400 and < 500 ? 400 : 502);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var content = root.TryGetProperty("choices", out var choices) &&
                      choices.ValueKind == JsonValueKind.Array &&
                      choices.GetArrayLength() > 0 &&
                      choices[0].TryGetProperty("message", out var msg) &&
                      msg.TryGetProperty("content", out var text)
            ? text.GetString() ?? string.Empty
            : string.Empty;

        var usage = ParseOpenAiUsage(root);
        return new ProviderCallResult(content, usage);
    }

    public async IAsyncEnumerable<ModelStreamChunk> StreamAsync(
        ProviderCallContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var endpoint = $"{context.BaseUrl.TrimEnd('/')}/chat/completions";
        using var req = BuildRequest(endpoint, context, stream: true);
        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!resp.IsSuccessStatusCode)
        {
            var errBody = SecretMasking.Redact(await resp.Content.ReadAsStringAsync(ct), context.ApiKey);
            throw new ModelGatewayException(
                "provider_http_error",
                $"Le fournisseur '{context.ProviderCode}' a répondu HTTP {(int)resp.StatusCode}. {Truncate(errBody, 240)}",
                502);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        TokenUsage? finalUsage = null;
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                break;

            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line["data:".Length..].Trim();
            if (data == "[DONE]")
                break;
            if (string.IsNullOrWhiteSpace(data))
                continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;

            if (root.TryGetProperty("usage", out _) && ParseOpenAiUsage(root) is { Source: MeasurementSource.ProviderResponse } parsed)
                finalUsage = parsed;

            string? delta = null;
            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("delta", out var d) &&
                d.TryGetProperty("content", out var c) &&
                c.ValueKind == JsonValueKind.String)
            {
                delta = c.GetString();
            }

            if (!string.IsNullOrEmpty(delta))
                yield return new ModelStreamChunk(delta, IsCompleted: false);
        }

        yield return new ModelStreamChunk(
            TextDelta: null,
            IsCompleted: true,
            FinalUsage: finalUsage ?? new TokenUsage(null, null, null, null, MeasurementSource.Unavailable));
    }

    private static HttpRequestMessage BuildRequest(string endpoint, ProviderCallContext ctx, bool stream)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = ctx.ModelCode,
            ["messages"] = ctx.Messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
            ["max_tokens"] = ctx.MaxTokens,
            ["temperature"] = ctx.Temperature,
            ["stream"] = stream
        };
        if (stream)
            payload["stream_options"] = new { include_usage = true };

        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrWhiteSpace(ctx.ApiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ctx.ApiKey);

        return req;
    }

    private static TokenUsage ParseOpenAiUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return new TokenUsage(null, null, null, null, MeasurementSource.Unavailable);

        static int? TryInt(JsonElement el, string prop) =>
            el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number
                ? v.GetInt32()
                : null;

        var input = TryInt(u, "prompt_tokens");
        var output = TryInt(u, "completion_tokens");
        if (input is null && output is null)
            return new TokenUsage(null, null, null, null, MeasurementSource.Unavailable);

        var cached = u.TryGetProperty("prompt_tokens_details", out var pd) ? TryInt(pd, "cached_tokens") : null;
        var reasoning = u.TryGetProperty("completion_tokens_details", out var cd) ? TryInt(cd, "reasoning_tokens") : null;

        return new TokenUsage(input, output, cached, reasoning, MeasurementSource.ProviderResponse);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}

/// <summary>
/// Adaptateur natif Anthropic Messages API (/v1/messages).
/// </summary>
public sealed class AnthropicProviderAdapter(HttpClient httpClient) : IProviderAdapter
{
    private const string AnthropicVersion = "2023-06-01";

    public ProviderKind Kind => ProviderKind.Anthropic;

    public async Task<ProviderCallResult> CompleteAsync(ProviderCallContext context, CancellationToken ct = default)
    {
        var endpoint = $"{context.BaseUrl.TrimEnd('/')}/v1/messages";
        using var req = BuildRequest(endpoint, context, stream: false);
        using var resp = await httpClient.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
        {
            var safeDetail = SecretMasking.Redact(body, context.ApiKey);
            throw new ModelGatewayException(
                "provider_http_error",
                $"Le fournisseur Anthropic a répondu HTTP {(int)resp.StatusCode}. {Truncate(safeDetail, 240)}",
                (int)resp.StatusCode is >= 400 and < 500 ? 400 : 502);
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var sb = new StringBuilder();
        if (root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var t) && t.GetString() == "text" &&
                    block.TryGetProperty("text", out var txt))
                {
                    sb.Append(txt.GetString());
                }
            }
        }

        var usage = ParseAnthropicUsage(root);
        return new ProviderCallResult(sb.ToString(), usage);
    }

    public async IAsyncEnumerable<ModelStreamChunk> StreamAsync(
        ProviderCallContext context,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var endpoint = $"{context.BaseUrl.TrimEnd('/')}/v1/messages";
        using var req = BuildRequest(endpoint, context, stream: true);
        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (!resp.IsSuccessStatusCode)
        {
            var safeDetail = SecretMasking.Redact(await resp.Content.ReadAsStringAsync(ct), context.ApiKey);
            throw new ModelGatewayException(
                "provider_http_error",
                $"Le fournisseur Anthropic a répondu HTTP {(int)resp.StatusCode}. {Truncate(safeDetail, 240)}",
                502);
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        int? inputTokens = null;
        int? outputTokens = null;
        int? cachedTokens = null;

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                break;

            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var data = line["data:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(data))
                continue;

            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            var evtType = root.TryGetProperty("type", out var t) ? t.GetString() : null;

            if (evtType == "message_start" &&
                root.TryGetProperty("message", out var msg) &&
                msg.TryGetProperty("usage", out var startUsage))
            {
                if (startUsage.TryGetProperty("input_tokens", out var it) && it.ValueKind == JsonValueKind.Number)
                    inputTokens = it.GetInt32();
                if (startUsage.TryGetProperty("cache_read_input_tokens", out var ctEl) && ctEl.ValueKind == JsonValueKind.Number)
                    cachedTokens = ctEl.GetInt32();
            }
            else if (evtType == "content_block_delta" &&
                     root.TryGetProperty("delta", out var delta) &&
                     delta.TryGetProperty("text", out var txtEl) &&
                     txtEl.ValueKind == JsonValueKind.String)
            {
                yield return new ModelStreamChunk(txtEl.GetString(), IsCompleted: false);
            }
            else if (evtType == "message_delta" &&
                     root.TryGetProperty("usage", out var endUsage) &&
                     endUsage.TryGetProperty("output_tokens", out var ot) &&
                     ot.ValueKind == JsonValueKind.Number)
            {
                outputTokens = ot.GetInt32();
            }
        }

        var usage = (inputTokens is not null || outputTokens is not null)
            ? new TokenUsage(inputTokens, outputTokens, cachedTokens, null, MeasurementSource.ProviderResponse)
            : new TokenUsage(null, null, null, null, MeasurementSource.Unavailable);

        yield return new ModelStreamChunk(null, IsCompleted: true, FinalUsage: usage);
    }

    private static HttpRequestMessage BuildRequest(string endpoint, ProviderCallContext ctx, bool stream)
    {
        var systemText = string.Join("\n\n", ctx.Messages
            .Where(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Content));

        var nonSystem = ctx.Messages
            .Where(m => !string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase))
            .Select(m => new { role = m.Role, content = m.Content })
            .ToArray();

        var payload = new Dictionary<string, object?>
        {
            ["model"] = ctx.ModelCode,
            ["max_tokens"] = ctx.MaxTokens,
            ["temperature"] = ctx.Temperature,
            ["messages"] = nonSystem,
            ["stream"] = stream
        };
        if (!string.IsNullOrWhiteSpace(systemText))
            payload["system"] = systemText;

        var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-api-key", ctx.ApiKey);
        req.Headers.Add("anthropic-version", AnthropicVersion);
        return req;
    }

    private static TokenUsage ParseAnthropicUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object)
            return new TokenUsage(null, null, null, null, MeasurementSource.Unavailable);

        var input = u.TryGetProperty("input_tokens", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt32() : (int?)null;
        var output = u.TryGetProperty("output_tokens", out var o) && o.ValueKind == JsonValueKind.Number ? o.GetInt32() : (int?)null;
        var cached = u.TryGetProperty("cache_read_input_tokens", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : (int?)null;

        return (input is null && output is null)
            ? new TokenUsage(null, null, null, null, MeasurementSource.Unavailable)
            : new TokenUsage(input, output, cached, null, MeasurementSource.ProviderResponse);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
