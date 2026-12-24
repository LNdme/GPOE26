using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Chat.Service;
using GPOE26.Agent.Abstractions;
using GPOE26.ServiceDefaults.Llm;
using Microsoft.Extensions.Logging;

namespace Chat.Endpoints;

public sealed record PaperChatTurn(string Role, string Content);

public sealed record AskPaperRequest(
    string Message,
    string? QuotedText = null,
    IReadOnlyList<string>? MentionedPaperIds = null,
    IReadOnlyList<PaperChatTurn>? History = null,
    string? Model = null,
    string? Mode = null,
    string? PaperTitle = null,
    string? LocalExtractedText = null);

public sealed record PaperChatDoneDto(
    string Answer,
    string? Model,
    IReadOnlyList<int> CitedPages,
    bool UsedFullText,
    int PageCount);

/// <summary>
/// Assistant scientifique dédié aux articles arXiv (lecteur 3 colonnes et page Assistant autonome).
/// Contrairement à un simple résumé d'abstract, cet endpoint récupère le texte intégral paginé
/// (via ApiService ou contexte local hors ligne), sélectionne les sections et passages pertinents
/// ainsi que les articles mentionnés par @, et diffuse la réponse en NDJSON avec citations [pN].
/// </summary>
public static class PaperAssistantEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex PageCitationRegex = new(@"\[p\.?\s*(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MentionIdRegex = new(@"@(\d{4}\.\d{4,5}|[a-z\-]+/\d{7})", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private sealed record RemotePaperSection(string Id, string? Number, string Title, int Level, int StartPage);
    private sealed record RemotePaperFigure(string Url, string? Caption, int? PageNumber);
    private sealed record RemotePaperContent(
        string Id,
        string Title,
        IReadOnlyList<string> Authors,
        string Abstract,
        int PageCount,
        IReadOnlyList<RemotePaperSection> Sections,
        IReadOnlyList<RemotePaperFigure> Figures,
        string FullText);

    public static void MapPaperAssistantEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/tutor/papers")
            .WithTags("Assistant Articles")
            .RequireAuthorization();

        // Chat sur un article précis (+ éventuelles mentions @ d'autres articles)
        group.MapPost("/{paperId}/chat/stream", async (
            string paperId,
            AskPaperRequest req,
            ClaimsPrincipal principal,
            HttpContext http,
            IHttpClientFactory httpFactory,
            IAgentProfileCatalog profiles,
            LlmClient llm,
            AiQuota quota,
            ILogger<LlmClient> logger,
            CancellationToken ct) =>
        {
            await StreamPaperAnswerAsync(
                Uri.UnescapeDataString(paperId),
                req,
                principal,
                http,
                httpFactory,
                profiles,
                llm,
                quota,
                logger,
                ct);
            return Results.Empty;
        })
        .WithSummary("Interroger l'assistant sur le texte intégral d'un article arXiv (streaming NDJSON)");

        // Chat autonome (page Assistant seule) avec mentions @ d'articles éventuelles
        group.MapPost("/chat/stream", async (
            AskPaperRequest req,
            ClaimsPrincipal principal,
            HttpContext http,
            IHttpClientFactory httpFactory,
            IAgentProfileCatalog profiles,
            LlmClient llm,
            AiQuota quota,
            ILogger<LlmClient> logger,
            CancellationToken ct) =>
        {
            await StreamPaperAnswerAsync(
                primaryPaperId: null,
                req,
                principal,
                http,
                httpFactory,
                profiles,
                llm,
                quota,
                logger,
                ct);
            return Results.Empty;
        })
        .WithSummary("Assistant scientifique autonome avec support des mentions @ d'articles arXiv (streaming NDJSON)");
    }

    private static async Task StreamPaperAnswerAsync(
        string? primaryPaperId,
        AskPaperRequest req,
        ClaimsPrincipal principal,
        HttpContext http,
        IHttpClientFactory httpFactory,
        IAgentProfileCatalog profiles,
        LlmClient llm,
        AiQuota quota,
        ILogger<LlmClient> logger,
        CancellationToken ct)
    {
        var question = req.Message?.Trim() ?? "";
        if (question.Length == 0 && string.IsNullOrWhiteSpace(req.QuotedText))
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { message = "Posez une question ou sélectionnez un extrait à analyser." }, ct);
            return;
        }
        if (question.Length > 4000)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { message = "La question est trop longue (4 000 caractères max)." }, ct);
            return;
        }

        var userId = TryUserId(principal);
        if (userId is not null)
        {
            var check = await quota.CheckAsync(userId.Value, AiFeatures.Tutor, ct);
            if (check.Refusal is { } refusal)
            {
                http.Response.StatusCode = 403;
                await http.Response.WriteAsJsonAsync(new { message = refusal }, ct);
                return;
            }
        }

        http.Response.ContentType = "application/x-ndjson; charset=utf-8";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        async Task WriteEventAsync(object payload)
        {
            await http.Response.WriteAsync(JsonSerializer.Serialize(payload, Json) + "\n", ct);
            await http.Response.Body.FlushAsync(ct);
        }

        await WriteEventAsync(new { type = "start" });

        // Collecter tous les articles à charger (article principal + mentions @ explicites ou dans le texte)
        var mentioned = new List<string>();
        if (req.MentionedPaperIds is not null)
            mentioned.AddRange(req.MentionedPaperIds.Where(id => !string.IsNullOrWhiteSpace(id)));
        foreach (Match m in MentionIdRegex.Matches(question))
            mentioned.Add(m.Groups[1].Value);

        var distinctMentioned = mentioned
            .Select(m => m.Trim())
            .Where(m => !string.Equals(m, primaryPaperId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToList();

        var bearer = http.Request.Headers.Authorization.ToString();
        RemotePaperContent? primary = null;
        var comparisons = new List<RemotePaperContent>();

        if (!string.IsNullOrWhiteSpace(primaryPaperId))
        {
            await WriteEventAsync(new { type = "status", text = "Lecture du texte intégral de l'article…" });
            primary = await FetchPaperContentAsync(httpFactory, primaryPaperId, bearer, ct);
        }

        if (distinctMentioned.Count > 0)
        {
            await WriteEventAsync(new { type = "status", text = $"Chargement de {distinctMentioned.Count} article(s) mentionné(s)…" });
            var tasks = distinctMentioned.Select(id => FetchPaperContentAsync(httpFactory, id, bearer, ct)).ToArray();
            await Task.WhenAll(tasks);
            foreach (var item in tasks.Select(t => t.Result))
            {
                if (item is not null) comparisons.Add(item);
            }
        }

        var usedFullText = (primary is { FullText.Length: > 0 })
            || !string.IsNullOrWhiteSpace(req.LocalExtractedText)
            || comparisons.Any(c => c.FullText.Length > 0);
        var pageCount = primary?.PageCount ?? 0;

        await WriteEventAsync(new { type = "status", text = "Analyse des sections et rédaction…" });

        var systemPrompt = BuildPaperSystemPrompt(profiles, primary, req.PaperTitle, req.LocalExtractedText, comparisons, question, req.QuotedText, req.Mode);
        var messages = new List<LlmMessage> { new("system", systemPrompt) };

        if (req.History is { Count: > 0 })
        {
            foreach (var turn in req.History.TakeLast(12))
            {
                if (string.IsNullOrWhiteSpace(turn.Content)) continue;
                var role = turn.Role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "assistant" : "user";
                messages.Add(new LlmMessage(role, turn.Content));
            }
        }

        var userMessage = string.IsNullOrWhiteSpace(req.QuotedText)
            ? question
            : $"Extrait sélectionné dans le document :\n> {req.QuotedText.Trim()}\n\nQuestion : {(question.Length > 0 ? question : "Explique cet extrait dans son contexte.")}";
        messages.Add(new LlmMessage("user", userMessage));

        var temperature = req.Mode?.ToLowerInvariant() switch
        {
            "fast" or "rapide" => 0.25,
            "deep" or "approfondi" => 0.35,
            _ => 0.3
        };
        var maxTokens = req.Mode?.ToLowerInvariant() switch
        {
            "fast" or "rapide" => 1600,
            "deep" or "approfondi" => 4000,
            _ => 2800
        };

        var reply = new StringBuilder();
        var info = new LlmCallInfo { Preferred = string.IsNullOrWhiteSpace(req.Model) ? null : req.Model };
        try
        {
            await foreach (var piece in llm.StreamAsync(messages, maxTokens: maxTokens, temperature: temperature, info: info, ct: ct))
            {
                reply.Append(piece);
                await WriteEventAsync(new { type = "delta", text = piece });
            }
        }
        catch (LlmNotConfiguredException)
        {
            await WriteEventAsync(new { type = "error", message = "Aucune clé LLM n'est configurée sur le serveur (LLM__ApiKey)." });
            return;
        }
        catch (LlmUnavailableException ex)
        {
            logger.LogWarning(ex, "Assistant article indisponible");
            await WriteEventAsync(new { type = "error", message = "Le modèle d'IA est momentanément indisponible. Réessayez dans un instant." });
            return;
        }

        var finalAnswer = LlmClient.StripThinking(reply.ToString())?.Trim() ?? "";
        var citedPages = ExtractCitedPages(finalAnswer);

        if (userId is not null)
            await quota.RecordAsync(userId.Value, AiFeatures.Tutor, ct);

        await WriteEventAsync(new
        {
            type = "done",
            answer = finalAnswer,
            model = info.Model,
            citedPages,
            usedFullText,
            pageCount
        });
    }

    public static IReadOnlyList<int> ExtractCitedPages(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var set = new SortedSet<int>();
        foreach (Match m in PageCitationRegex.Matches(text))
        {
            if (int.TryParse(m.Groups[1].Value, out var page) && page > 0 && page <= 500)
                set.Add(page);
        }
        return set.ToList();
    }

    /// <summary>Sélectionne les passages pertinents du texte intégral paginé [p. N] pour répondre précisément à la question.</summary>
    public static string SelectRelevantFullText(string fullText, string question, string? quotedText, int maxChars = 22000)
    {
        if (string.IsNullOrWhiteSpace(fullText)) return "";
        if (fullText.Length <= maxChars) return fullText;

        var pages = SplitByPageMarkers(fullText);
        if (pages.Count == 0)
            return fullText[..maxChars];

        var query = $"{question} {quotedText ?? ""}";
        var terms = Regex.Matches(query.ToLowerInvariant(), @"[\p{L}\p{N}]{3,}")
            .Select(m => m.Value)
            .Distinct()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var scored = new List<(int Index, int PageNum, double Score, string Text)>();
        for (var i = 0; i < pages.Count; i++)
        {
            var (pageNum, content) = pages[i];
            double score = i == 0 ? 1.5 : 0.2;
            var lower = content.ToLowerInvariant();
            foreach (var term in terms)
            {
                if (lower.Contains(term, StringComparison.Ordinal))
                    score += 2.0;
            }
            if (!string.IsNullOrWhiteSpace(quotedText) && quotedText.Length >= 15)
            {
                var probe = quotedText.Trim()[..Math.Min(40, quotedText.Trim().Length)];
                if (content.Contains(probe, StringComparison.OrdinalIgnoreCase))
                    score += 25.0;
            }
            scored.Add((i, pageNum, score, content));
        }

        // Toujours inclure la page 1 + les pages les mieux scorées jusqu'au budget
        var selectedIndices = new HashSet<int> { 0 };
        var budget = Math.Min(pages[0].Text.Length, 3200);
        foreach (var item in scored.OrderByDescending(x => x.Score))
        {
            if (selectedIndices.Contains(item.Index)) continue;
            var cost = Math.Min(item.Text.Length, 3200);
            if (budget + cost > maxChars && selectedIndices.Count >= 4) break;
            selectedIndices.Add(item.Index);
            budget += cost;
        }

        var sb = new StringBuilder();
        foreach (var idx in selectedIndices.OrderBy(i => i))
        {
            var (pageNum, content) = pages[idx];
            sb.Append("[p. ").Append(pageNum).AppendLine("]");
            sb.AppendLine(content.Length > 3400 ? content[..3400] + "…" : content);
            sb.AppendLine();
        }
        return sb.ToString().Trim();
    }

    private static List<(int PageNum, string Text)> SplitByPageMarkers(string fullText)
    {
        var matches = Regex.Matches(fullText, @"\[p\.\s*(\d+)\]", RegexOptions.IgnoreCase);
        if (matches.Count == 0) return [(1, fullText)];

        var pages = new List<(int, string)>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            var pageNum = int.Parse(matches[i].Groups[1].Value);
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : fullText.Length;
            var body = fullText[start..end].Trim();
            if (body.Length > 0)
                pages.Add((pageNum, body));
        }
        return pages;
    }

    private static string BuildPaperSystemPrompt(
        IAgentProfileCatalog profiles,
        RemotePaperContent? primary,
        string? fallbackTitle,
        string? localExtractedText,
        IReadOnlyList<RemotePaperContent> comparisons,
        string question,
        string? quotedText,
        string? mode)
    {
        var basePrompt = profiles.TryGet(AgentProfileIds.PaperAssistant, out var profile)
            ? profile.Instructions
            : "Tu es l'assistant scientifique de GPOE26. Analyse le texte intégral des articles et cite les pages [pN].";

        var sb = new StringBuilder();
        sb.AppendLine(basePrompt);

        if (string.Equals(mode, "deep", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "approfondi", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("\nMode Approfondi activé : détaille les hypothèses, les équations, les protocoles expérimentaux, les limites et les contre-exemples.");
        else if (string.Equals(mode, "fast", StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "rapide", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine("\nMode Rapide activé : va droit au but avec des points structurés, chiffrés et sourcés.");

        if (primary is not null)
        {
            sb.AppendLine();
            sb.AppendLine($"=== ARTICLE PRINCIPAL : arXiv:{primary.Id} ===");
            sb.AppendLine($"Titre : {primary.Title}");
            if (primary.Authors.Count > 0)
                sb.AppendLine($"Auteurs : {string.Join(", ", primary.Authors)}");
            sb.AppendLine($"Pages : {primary.PageCount}");
            if (primary.Sections.Count > 0)
            {
                sb.AppendLine("Sommaire :");
                foreach (var s in primary.Sections.Take(30))
                    sb.AppendLine($"  - {(string.IsNullOrEmpty(s.Number) ? "" : s.Number + " ")}{s.Title} [p{s.StartPage}]");
            }
            sb.AppendLine($"Résumé : {primary.Abstract}");

            var sourceText = !string.IsNullOrWhiteSpace(primary.FullText) ? primary.FullText : (localExtractedText ?? "");
            if (!string.IsNullOrWhiteSpace(sourceText))
            {
                sb.AppendLine("\n<texte_integral>");
                sb.AppendLine(SelectRelevantFullText(sourceText, question, quotedText, comparisons.Count > 0 ? 15000 : 22000));
                sb.AppendLine("</texte_integral>");
            }
        }
        else if (!string.IsNullOrWhiteSpace(localExtractedText))
        {
            sb.AppendLine();
            sb.AppendLine($"=== DOCUMENT LOCAL : {fallbackTitle ?? "Article"} ===");
            sb.AppendLine("<texte_integral>");
            sb.AppendLine(SelectRelevantFullText(localExtractedText, question, quotedText, 20000));
            sb.AppendLine("</texte_integral>");
        }

        foreach (var comp in comparisons)
        {
            sb.AppendLine();
            sb.AppendLine($"=== ARTICLE MENTIONNÉ (@{comp.Id}) : {comp.Title} ===");
            sb.AppendLine($"Auteurs : {string.Join(", ", comp.Authors.Take(6))}");
            sb.AppendLine($"Résumé : {comp.Abstract}");
            if (!string.IsNullOrWhiteSpace(comp.FullText))
            {
                sb.AppendLine("<texte_integral>");
                sb.AppendLine(SelectRelevantFullText(comp.FullText, question, null, 7000));
                sb.AppendLine("</texte_integral>");
            }
        }

        if (primary is null && string.IsNullOrWhiteSpace(localExtractedText) && comparisons.Count == 0)
        {
            sb.AppendLine("\nAucun article n'est actuellement attaché. Réponds de façon rigoureuse et rappelle à l'utilisateur qu'il peut taper '@' suivi d'un identifiant arXiv (ex. @2401.00001) ou ouvrir un article dans Explorer pour l'analyser en texte intégral.");
        }

        return sb.ToString();
    }

    private static async Task<RemotePaperContent?> FetchPaperContentAsync(
        IHttpClientFactory httpFactory,
        string paperId,
        string bearer,
        CancellationToken ct)
    {
        try
        {
            var client = httpFactory.CreateClient("explorer-site");
            using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/explore/papers/{Uri.EscapeDataString(paperId)}/content");
            if (!string.IsNullOrWhiteSpace(bearer))
                req.Headers.TryAddWithoutValidation("Authorization", bearer);

            using var res = await client.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            return await res.Content.ReadFromJsonAsync<RemotePaperContent>(Json, ct);
        }
        catch
        {
            return null;
        }
    }

    private static Guid? TryUserId(ClaimsPrincipal user)
    {
        var raw = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}
