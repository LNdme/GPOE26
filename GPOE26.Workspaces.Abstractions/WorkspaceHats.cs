using System.Security.Claims;

namespace GPOE26.Workspaces.Abstractions;

/// <summary>
/// Casquettes fonctionnelles (lot P3c) : la plateforme ne catégorise pas les personnes par statut figé.
/// Toute personne authentifiée peut apprendre (<see cref="Learner"/>) ; les autres casquettes découlent
/// des espaces actifs et des relations (parent, enseignant/formateur, gestionnaire, payeur).
/// </summary>
public static class WorkspaceHats
{
    public const string Learner = "learner";
    public const string Guardian = "guardian";
    public const string Teacher = "teacher";
    public const string Manager = "manager";
    public const string Payer = "payer";

    /// <summary>
    /// Vérifie si le jeton courant confère la casquette demandée, à partir :
    /// 1) du claim « hats » émis par le service User ;
    /// 2) des rôles de l'espace actif (« workspace_role ») ;
    /// 3) d'un repli rétrocompatible sur le claim « role » pour les jetons antérieurs au lot P3.
    /// </summary>
    public static bool HasHat(this ClaimsPrincipal principal, string hat)
    {
        if (principal.Identity?.IsAuthenticated != true)
            return false;

        // Toute personne authentifiée peut apprendre.
        if (string.Equals(hat, Learner, StringComparison.OrdinalIgnoreCase))
            return true;

        var hatClaims = principal.FindAll("hats").Select(c => c.Value).ToList();
        if (hatClaims.Any(h => string.Equals(h, hat, StringComparison.OrdinalIgnoreCase)))
            return true;

        if (principal.TryGetWorkspaceContext(out var workspace) && workspace is not null)
        {
            var matchedWorkspaceRole = hat.ToLowerInvariant() switch
            {
                Teacher => workspace.HasAnyRole(WorkspaceRoles.Instructor),
                Manager => workspace.HasAnyRole(WorkspaceRoles.Owner, WorkspaceRoles.Admin),
                Guardian => workspace.HasAnyRole(WorkspaceRoles.Guardian),
                _ => false
            };
            if (matchedWorkspaceRole)
                return true;
        }

        // Repli rétrocompatible sur l'ancien claim "role" uniquement si aucun claim "hats" n'était présent.
        if (hatClaims.Count == 0)
        {
            var role = principal.FindFirst("role")?.Value ?? principal.FindFirst(ClaimTypes.Role)?.Value;
            return hat.ToLowerInvariant() switch
            {
                Teacher => string.Equals(role, "Teacher", StringComparison.OrdinalIgnoreCase),
                Guardian => string.Equals(role, "Parent", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
        }

        return false;
    }

    public static bool HasAnyHat(this ClaimsPrincipal principal, params string[] hats) =>
        hats.Any(principal.HasHat);

    public static IReadOnlyCollection<string> EffectiveHats(this ClaimsPrincipal principal)
    {
        var hats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (principal.Identity?.IsAuthenticated != true)
            return hats;

        hats.Add(Learner);
        foreach (var h in new[] { Guardian, Teacher, Manager, Payer })
        {
            if (principal.HasHat(h))
                hats.Add(h);
        }
        return hats;
    }
}
