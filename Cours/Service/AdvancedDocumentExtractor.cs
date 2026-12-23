using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cours.Service;

public sealed record ExtractedDocument(string Title, string Markdown, string SourceFormat);

/// <summary>
/// Ingestion avancée (lot P2) pour les formats scientifiques et techniques :
/// notebooks Jupyter (.ipynb), fichiers Markdown (.md) et texte brut (.txt).
/// </summary>
public static partial class AdvancedDocumentExtractor
{
    private const int MaxCellOutputChars = 1200;

    /// <summary>
    /// Identifie si la ressource correspond à un notebook Jupyter, un document Markdown ou un texte brut.
    /// Retourne "ipynb", "markdown", "text", ou null (HTML/PDF/autre).
    /// </summary>
    public static string? DetectFormat(string? mediaType, string? fileName, Uri? uri, ReadOnlySpan<byte> data)
    {
        var ext = Path.GetExtension(fileName ?? (uri is not null ? Path.GetFileName(uri.AbsolutePath) : "") ?? "").ToLowerInvariant();
        var mime = (mediaType ?? "").Trim().ToLowerInvariant();

        if (ext == ".ipynb" || mime == "application/x-ipynb+json")
            return "ipynb";

        if (mime is "application/json" or "text/plain" or "" && LooksLikeNotebookJson(data))
            return "ipynb";

        if (ext is ".md" or ".markdown" or ".mdx" || mime is "text/markdown" or "text/x-markdown")
            return "markdown";

        if (ext == ".txt" || mime == "text/plain")
            return "text";

        return null;
    }

    /// <summary>Convertit un notebook Jupyter (.ipynb) en Markdown structuré (cellules Markdown, code et sorties bornées).</summary>
    public static ExtractedDocument ExtractJupyterNotebook(byte[] data, string? fallbackTitle)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new CourseImportException("Ce notebook Jupyter (.ipynb) contient un JSON invalide.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("cells", out var cellsEl) ||
                cellsEl.ValueKind != JsonValueKind.Array)
            {
                throw new CourseImportException("Ce fichier .ipynb ne contient pas de tableau de cellules Jupyter valide.");
            }

            var language = DetectNotebookLanguage(root);
            var sb = new StringBuilder();
            string? detectedTitle = null;

            foreach (var cell in cellsEl.EnumerateArray())
            {
                if (cell.ValueKind != JsonValueKind.Object) continue;
                var cellType = cell.TryGetProperty("cell_type", out var ctEl) && ctEl.ValueKind == JsonValueKind.String
                    ? ctEl.GetString()
                    : null;
                var source = ReadTextField(cell, "source").Replace("\r\n", "\n").Trim();
                if (string.IsNullOrWhiteSpace(source)) continue;

                switch (cellType)
                {
                    case "markdown":
                        detectedTitle ??= ExtractFirstHeading(source);
                        sb.AppendLine(source);
                        sb.AppendLine();
                        break;

                    case "code":
                        sb.Append("```").AppendLine(language);
                        sb.AppendLine(source);
                        sb.AppendLine("```");
                        sb.AppendLine();

                        var output = ExtractCellOutputs(cell);
                        if (!string.IsNullOrWhiteSpace(output))
                        {
                            sb.AppendLine("**Sortie :**");
                            sb.AppendLine("```text");
                            sb.AppendLine(output);
                            sb.AppendLine("```");
                            sb.AppendLine();
                        }
                        break;

                    case "raw":
                        sb.AppendLine("```text");
                        sb.AppendLine(source);
                        sb.AppendLine("```");
                        sb.AppendLine();
                        break;
                }
            }

            var markdown = PdfMarkdownBuilder.RemoveControlChars(sb.ToString().Trim());
            var title = !string.IsNullOrWhiteSpace(detectedTitle)
                ? detectedTitle
                : !string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle : "Notebook importé";

            return new ExtractedDocument(title, markdown, "ipynb");
        }
    }

    /// <summary>Lit un fichier Markdown (.md) ou texte brut (.txt) en nettoyant BOM et caractères de contrôle.</summary>
    public static ExtractedDocument ExtractMarkdownOrText(byte[] data, string? fallbackTitle, bool isMarkdown)
    {
        var raw = DecodeUtf8WithoutBom(data).Replace("\r\n", "\n").Replace('\r', '\n');
        var cleaned = PdfMarkdownBuilder.RemoveControlChars(raw).Trim();
        var detectedTitle = isMarkdown ? ExtractFirstHeading(cleaned) : null;
        var title = !string.IsNullOrWhiteSpace(detectedTitle)
            ? detectedTitle
            : !string.IsNullOrWhiteSpace(fallbackTitle) ? fallbackTitle : "Document importé";

        return new ExtractedDocument(title, cleaned, isMarkdown ? "markdown" : "text");
    }

    private static bool LooksLikeNotebookJson(ReadOnlySpan<byte> data)
    {
        var sampleLen = Math.Min(data.Length, 4096);
        if (sampleLen < 20) return false;
        var text = DecodeUtf8WithoutBom(data[..sampleLen]).TrimStart();
        if (!text.StartsWith('{')) return false;
        return text.Contains("\"cells\"", StringComparison.Ordinal) &&
               (text.Contains("\"nbformat\"", StringComparison.Ordinal) || text.Contains("\"cell_type\"", StringComparison.Ordinal));
    }

    private static string DetectNotebookLanguage(JsonElement root)
    {
        if (root.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            if (meta.TryGetProperty("language_info", out var langInfo) &&
                langInfo.ValueKind == JsonValueKind.Object &&
                langInfo.TryGetProperty("name", out var nameEl) &&
                nameEl.ValueKind == JsonValueKind.String &&
                SafeFenceLang(nameEl.GetString()) is { } lang1)
                return lang1;

            if (meta.TryGetProperty("kernelspec", out var kernel) &&
                kernel.ValueKind == JsonValueKind.Object &&
                kernel.TryGetProperty("language", out var kLang) &&
                kLang.ValueKind == JsonValueKind.String &&
                SafeFenceLang(kLang.GetString()) is { } lang2)
                return lang2;
        }
        return "python";
    }

    private static string? SafeFenceLang(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = new string(raw.Trim().ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '+' or '#' or '-' or '_').ToArray());
        return cleaned.Length is > 0 and <= 24 ? cleaned : null;
    }

    private static string ExtractCellOutputs(JsonElement cell)
    {
        if (!cell.TryGetProperty("outputs", out var outputsEl) || outputsEl.ValueKind != JsonValueKind.Array)
            return "";

        var sb = new StringBuilder();
        foreach (var output in outputsEl.EnumerateArray())
        {
            if (output.ValueKind != JsonValueKind.Object) continue;
            var outputType = output.TryGetProperty("output_type", out var otEl) && otEl.ValueKind == JsonValueKind.String
                ? otEl.GetString()
                : null;

            string? chunk = outputType switch
            {
                "stream" => ReadTextField(output, "text"),
                "execute_result" or "display_data" => output.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
                    ? ReadTextField(dataEl, "text/plain")
                    : "",
                "error" => FormatErrorOutput(output),
                _ => null
            };

            if (string.IsNullOrWhiteSpace(chunk)) continue;
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(chunk.Replace("\r\n", "\n").TrimEnd());
            if (sb.Length >= MaxCellOutputChars)
                break;
        }

        var result = sb.ToString().Trim();
        return result.Length > MaxCellOutputChars
            ? result[..MaxCellOutputChars].TrimEnd() + "\n[… sortie tronquée]"
            : result;
    }

    private static string FormatErrorOutput(JsonElement output)
    {
        var ename = output.TryGetProperty("ename", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : "Error";
        var evalue = output.TryGetProperty("evalue", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() : "";
        return string.IsNullOrWhiteSpace(evalue) ? ename ?? "Error" : $"{ename}: {evalue}";
    }

    private static string ReadTextField(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var el)) return "";
        if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? "";
        if (el.ValueKind == JsonValueKind.Array)
        {
            var sb = new StringBuilder();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    sb.Append(item.GetString());
            }
            return sb.ToString();
        }
        return "";
    }

    private static string DecodeUtf8WithoutBom(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            data = data[3..];
        return Encoding.UTF8.GetString(data);
    }

    private static string? ExtractFirstHeading(string markdown)
    {
        var match = FirstHeadingRegex().Match(markdown);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    [GeneratedRegex(@"^#{1,2}[ \t]+(.+)$", RegexOptions.Multiline)]
    private static partial Regex FirstHeadingRegex();
}
