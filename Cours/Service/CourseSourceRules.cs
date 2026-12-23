using Cours.Model;

namespace Cours.Service;

public static class CourseSourceRules
{
    public static bool IsDuplicate(IEnumerable<CourseSource> existing, CourseSource candidate) =>
        existing.Any(source =>
            (!string.IsNullOrWhiteSpace(candidate.Identifier) &&
             string.Equals(source.Identifier, candidate.Identifier, StringComparison.OrdinalIgnoreCase)) ||
            (!string.IsNullOrWhiteSpace(candidate.Url) &&
             string.Equals(NormalizeUrl(source.Url), NormalizeUrl(candidate.Url), StringComparison.OrdinalIgnoreCase)));

    public static string? NormalizeUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Fragment = ""
        };
        if ((builder.Scheme == "https" && builder.Port == 443) ||
            (builder.Scheme == "http" && builder.Port == 80))
            builder.Port = -1;
        var path = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped).TrimEnd('/');
        var query = uri.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        return builder.Uri.GetLeftPart(UriPartial.Authority) +
               (path.Length == 0 ? "" : $"/{path}") +
               (query.Length == 0 ? "" : $"?{query}");
    }
}
