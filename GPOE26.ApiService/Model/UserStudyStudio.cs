namespace GPOE26.ApiService.Model;

/// <summary>
/// État synchronisé de l'espace d'étude personnel d'un utilisateur (carnets, notes d'étude,
/// projets complexes, livrables, sessions et bibliothèque personnelle), partagé entre Web, Windows et l'agent IA.
/// </summary>
public sealed class UserStudyStudio
{
    public Guid UserId { get; set; }
    public string StateJson { get; set; } = "{}";
    public int Revision { get; set; } = 1;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
