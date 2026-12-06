namespace GPOE26.UI.Services;

public sealed record CourseDraftMetadata(string Title, string Subject);

public static class CourseDraftRules
{
    public const string Untitled = "Brouillon sans titre";
    public const string Unclassified = "À classer";

    public static CourseDraftMetadata NormalizeMetadata(string? title, string? subject) =>
        new(
            string.IsNullOrWhiteSpace(title) ? Untitled : title.Trim(),
            string.IsNullOrWhiteSpace(subject) ? Unclassified : subject.Trim());
}
