using System.ComponentModel.DataAnnotations;

namespace Cours.Model;

/// <summary>
/// Instantané horodaté d'un cours (lot P2 — Contenu vivant : « un cours partagé ne change jamais en silence »).
/// Permet l'historique des révisions, la comparaison entre versions et la restauration non destructive.
/// </summary>
public class CourseVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CourseId { get; set; }
    public Course Course { get; set; } = null!;

    public int VersionNumber { get; set; }

    [Required, MaxLength(200)]
    public string Title { get; set; } = string.Empty;

    [Required, MaxLength(100)]
    public string Subject { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Contenu Markdown complet du cours au moment de la capture.</summary>
    public string SnapshotMarkdown { get; set; } = string.Empty;

    [MaxLength(400)]
    public string? ChangeSummary { get; set; }

    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Annotation personnelle d'un utilisateur sur un cours ou un document (strictement privée à <see cref="UserId"/>).
/// Peut être rattachée à un numéro de page PDF et/ou à un passage cité.
/// </summary>
public class CourseAnnotation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CourseId { get; set; }
    public Course Course { get; set; } = null!;

    public Guid UserId { get; set; }

    /// <summary>Numéro de page PDF (1-based) lorsqu'elle porte sur une page précise.</summary>
    public int? PageNumber { get; set; }

    /// <summary>Passage surligné ou cité dans le cours.</summary>
    [MaxLength(1000)]
    public string? AnchorText { get; set; }

    [Required, MaxLength(4000)]
    public string Note { get; set; } = string.Empty;

    [Required, MaxLength(24)]
    public string Color { get; set; } = "yellow";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
