namespace GPOE26.ApiService.Model;

/// <summary>
/// Document personnel importé par l'utilisateur (PDF, livre, fiche Markdown, code ou spécification technique),
/// indexé avec son texte extrait paginé [p. N] pour la bibliothèque personnelle, les sources de projet et l'agent IA.
/// </summary>
public sealed class StudyDocument
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Title { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Kind { get; set; } = "PDF";
    public string Collection { get; set; } = "Documents";
    public string MimeType { get; set; } = "application/pdf";
    public long SizeBytes { get; set; }
    public int PageCount { get; set; }
    public string ExtractedText { get; set; } = "";
    public string? StoragePath { get; set; }
    public string? SourceUrl { get; set; }
    public string? LinkedProjectId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
