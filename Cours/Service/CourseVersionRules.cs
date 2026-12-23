using Cours.Model;

namespace Cours.Service;

public sealed record CourseVersionDiff(int AddedLines, int RemovedLines, IReadOnlyList<string> PreviewLines);

/// <summary>Règles pures de versionnement et d'annotations personnelles (lot P2 — Contenu vivant).</summary>
public static class CourseVersionRules
{
    private static readonly HashSet<string> AllowedColors = new(StringComparer.OrdinalIgnoreCase)
    {
        "yellow", "blue", "green", "pink"
    };

    /// <summary>Assemble le Markdown canonique d'un cours pour en capturer un instantané stable.</summary>
    public static string BuildSnapshotMarkdown(Course course)
    {
        if (course.Sections is { Count: > 0 })
        {
            return string.Join("\n\n", course.Sections
                .OrderBy(s => s.Order)
                .Select(s => s.Content?.Trim())
                .Where(c => !string.IsNullOrEmpty(c)));
        }
        return course.ExtractedText?.Trim() ?? string.Empty;
    }

    public static CourseVersion CreateSnapshot(Course course, int nextVersionNumber, Guid userId, string? summary) => new()
    {
        CourseId = course.Id,
        VersionNumber = Math.Max(1, nextVersionNumber),
        Title = course.Title.Length > 200 ? course.Title[..200] : course.Title,
        Subject = course.Subject.Length > 100 ? course.Subject[..100] : course.Subject,
        Description = course.Description,
        SnapshotMarkdown = BuildSnapshotMarkdown(course),
        ChangeSummary = TrimOptional(summary, 400),
        CreatedByUserId = userId,
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>Calcule un résumé de diff ligne à ligne entre deux versions d'un cours.</summary>
    public static CourseVersionDiff ComputeDiff(string? previousMarkdown, string currentMarkdown, int maxPreviewLines = 24)
    {
        var prevLines = SplitLines(previousMarkdown);
        var currLines = SplitLines(currentMarkdown);

        var prevCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in prevLines)
            prevCounts[line] = prevCounts.GetValueOrDefault(line) + 1;

        var currCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in currLines)
            currCounts[line] = currCounts.GetValueOrDefault(line) + 1;

        var removed = new List<string>();
        var remainingCurr = new Dictionary<string, int>(currCounts, StringComparer.Ordinal);
        foreach (var line in prevLines)
        {
            if (remainingCurr.TryGetValue(line, out var c) && c > 0)
                remainingCurr[line] = c - 1;
            else
                removed.Add(line);
        }

        var added = new List<string>();
        var remainingPrev = new Dictionary<string, int>(prevCounts, StringComparer.Ordinal);
        foreach (var line in currLines)
        {
            if (remainingPrev.TryGetValue(line, out var c) && c > 0)
                remainingPrev[line] = c - 1;
            else
                added.Add(line);
        }

        var preview = new List<string>(Math.Min(maxPreviewLines, removed.Count + added.Count));
        foreach (var line in removed.Take(maxPreviewLines / 2))
            preview.Add("- " + line);
        foreach (var line in added.Take(Math.Max(0, maxPreviewLines - preview.Count)))
            preview.Add("+ " + line);

        return new CourseVersionDiff(added.Count, removed.Count, preview);
    }

    public static string NormalizeAnnotationColor(string? color)
    {
        var trimmed = color?.Trim().ToLowerInvariant();
        return trimmed is not null && AllowedColors.Contains(trimmed) ? trimmed : "yellow";
    }

    private static string[] SplitLines(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? []
            : text.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();

    private static string? TrimOptional(string? text, int maxLength)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }
}
