using System.Text;
using UglyToad.PdfPig;

namespace GPOE26.ApiService.Studio;

public sealed record ExtractedStudyDocument(
    string Kind,
    string MimeType,
    int PageCount,
    string ExtractedText,
    string MetaSummary);

public sealed record StudyDocumentSummaryDto(
    Guid Id,
    string Title,
    string FileName,
    string Kind,
    string Collection,
    string MimeType,
    long SizeBytes,
    int PageCount,
    string Excerpt,
    string? LinkedProjectId,
    DateTime CreatedAt);

public sealed record StudyDocumentDetailDto(
    Guid Id,
    string Title,
    string FileName,
    string Kind,
    string Collection,
    string MimeType,
    long SizeBytes,
    int PageCount,
    string ExtractedText,
    string? LinkedProjectId,
    DateTime CreatedAt);

/// <summary>
/// Extraction sûre et bornée de documents d'étude importés (PDF via PdfPig avec repères [p. N],
/// Markdown, texte brut, LaTeX, code source et feuilles CSV/JSON).
/// </summary>
public static class StudyDocumentExtractor
{
    public const long MaxUploadBytes = 15 * 1024 * 1024; // 15 Mo
    private const int MaxExtractedChars = 160_000;
    private const int MaxPagesToExtract = 200;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".tex", ".rst", ".csv", ".json", ".yaml", ".yml",
        ".py", ".cs", ".js", ".ts", ".jsx", ".tsx", ".html", ".css", ".c", ".cpp", ".h", ".ino", ".sql"
    };

    public static bool IsSupportedFileName(string? fileName)
    {
        var ext = Path.GetExtension(fileName ?? "");
        return ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) || TextExtensions.Contains(ext);
    }

    public static (bool Ok, ExtractedStudyDocument? Document, string? Error) Extract(string fileName, byte[] bytes)
    {
        if (bytes is null || bytes.Length == 0)
            return (false, null, "Le fichier fourni est vide.");
        if (bytes.Length > MaxUploadBytes)
            return (false, null, "Le fichier dépasse la taille maximale autorisée (15 Mo).");

        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        if (ext == ".pdf")
            return ExtractPdf(bytes);

        if (TextExtensions.Contains(ext))
            return ExtractTextFile(ext, bytes);

        return (false, null, "Format non pris en charge. Importez un PDF, Markdown (.md), texte (.txt), LaTeX (.tex) ou fichier de code/données.");
    }

    private static (bool Ok, ExtractedStudyDocument? Document, string? Error) ExtractPdf(byte[] bytes)
    {
        // Vérification de la signature %PDF-
        if (bytes.Length < 5 || bytes[0] != 0x25 || bytes[1] != 0x50 || bytes[2] != 0x44 || bytes[3] != 0x46 || bytes[4] != 0x2D)
            return (false, null, "Le fichier ne semble pas être un document PDF valide.");

        try
        {
            using var doc = PdfDocument.Open(bytes);
            var totalPages = doc.NumberOfPages;
            var sb = new StringBuilder();
            var limit = Math.Min(totalPages, MaxPagesToExtract);

            for (var i = 1; i <= limit; i++)
            {
                var pageText = doc.GetPage(i).Text?.Trim() ?? "";
                if (pageText.Length == 0) continue;

                var header = $"[p. {i}]\n";
                if (sb.Length + header.Length + pageText.Length > MaxExtractedChars)
                {
                    var remaining = Math.Max(0, MaxExtractedChars - sb.Length - header.Length - 2);
                    if (remaining > 40)
                    {
                        sb.Append(header);
                        sb.Append(pageText[..remaining]).AppendLine("…");
                    }
                    break;
                }
                sb.Append(header).AppendLine(pageText).AppendLine();
            }

            var extracted = sb.ToString().Trim();
            var meta = totalPages > 0
                ? $"PDF · {totalPages} page{(totalPages > 1 ? "s" : "")} · {FormatSize(bytes.Length)}"
                : $"PDF · {FormatSize(bytes.Length)}";

            return (true, new ExtractedStudyDocument("PDF", "application/pdf", totalPages, extracted, meta), null);
        }
        catch (Exception)
        {
            return (false, null, "Impossible de lire ce PDF (fichier endommagé ou protégé par mot de passe).");
        }
    }

    private static (bool Ok, ExtractedStudyDocument? Document, string? Error) ExtractTextFile(string ext, byte[] bytes)
    {
        var raw = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF').Trim();
        if (raw.Length > MaxExtractedChars)
            raw = raw[..MaxExtractedChars] + "…";

        var kind = ext switch
        {
            ".md" or ".markdown" => "DOC",
            ".tex" => "ARTICLE",
            ".py" or ".cs" or ".js" or ".ts" or ".jsx" or ".tsx" or ".html" or ".css" or ".c" or ".cpp" or ".h" or ".ino" or ".sql" => "CODE",
            _ => "DOC"
        };
        var mime = ext switch
        {
            ".md" or ".markdown" => "text/markdown",
            ".json" => "application/json",
            ".html" => "text/html",
            ".csv" => "text/csv",
            _ => "text/plain"
        };

        var lines = raw.Length == 0 ? 0 : raw.Split('\n').Length;
        var pages = Math.Max(1, (int)Math.Ceiling(lines / 45.0));
        var text = string.IsNullOrWhiteSpace(raw) ? "" : $"[p. 1]\n{raw}";
        var meta = $"{kind} ({ext.TrimStart('.').ToUpperInvariant()}) · {lines} ligne{(lines > 1 ? "s" : "")} · {FormatSize(bytes.Length)}";
        return (true, new ExtractedStudyDocument(kind, mime, pages, text, meta), null);
    }

    public static string BuildExcerpt(string text, int maxChars = 220)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Document importé (aucun texte extrait).";
        var flat = string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
        return flat.Length <= maxChars ? flat : flat[..maxChars].TrimEnd() + "…";
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):0.#} Mo",
        >= 1024 => $"{bytes / 1024.0:0.#} Ko",
        _ => $"{bytes} o"
    };
}
