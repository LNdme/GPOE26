using System.Text.RegularExpressions;

namespace Cours.Service;

public static partial class CoursePhotoTranscription
{
    public static string ExtractText(string markdown)
    {
        var withoutImages = MarkdownImage().Replace(markdown, "");
        var withoutPhotoLinks = PhotoVerificationLink().Replace(withoutImages, "");
        return Regex.Replace(withoutPhotoLinks, @"\s+", " ").Trim();
    }

    [GeneratedRegex(@"!\[[^\]]*\]\([^)]+\)")]
    private static partial Regex MarkdownImage();

    [GeneratedRegex(@"(?m)^\s*\*?\[Voir la photo[^\r\n]*\*?\s*$")]
    private static partial Regex PhotoVerificationLink();
}
