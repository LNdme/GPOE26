using System.Security.Claims;
using User.Data;
using User.Helper;
using User.Model;
using User.Service;

using GPOE26.Workspaces.Abstractions;

namespace User.Endpoints;

/// <summary>
/// Politiques d'autorisation par casquettes (lot P3c : claim « hats » + rôles d'espace actif,
/// avec repli rétrocompatible sur le claim « role » pour les anciens jetons).
/// </summary>
public static class Policies
{
    public const string Student = nameof(UserRole.Student);
    public const string Teacher = nameof(UserRole.Teacher);
    public const string Parent = nameof(UserRole.Parent);

    public static IServiceCollection AddRolePolicies(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            .AddPolicy(Student, p => p.RequireAssertion(ctx => ctx.User.HasHat(WorkspaceHats.Learner)))
            .AddPolicy(Teacher, p => p.RequireAssertion(ctx => ctx.User.HasAnyHat(WorkspaceHats.Teacher, WorkspaceHats.Manager)))
            .AddPolicy(Parent, p => p.RequireAssertion(ctx => ctx.User.HasAnyHat(WorkspaceHats.Guardian, WorkspaceHats.Payer)));
        return services;
    }

    /// <summary>Utilisateur courant depuis le JWT (null si le compte n'existe plus).</summary>
    public static async Task<AppUser?> CurrentUserAsync(this UserContext db, ClaimsPrincipal principal) =>
        principal.GetUserId() is { } id ? await db.AppUsers.FindAsync(id) : null;

    /// <summary>
    /// Réserve un endpoint de la forme /organizations/{orgId}/… aux personnes qui ont, ACTIF, l'un de ces rôles
    /// dans l'espace. Vérifié en base à chaque appel, comme RequireAdmin.
    /// </summary>
    public static TBuilder RequireSpaceRole<TBuilder>(this TBuilder builder, params OrganizationRole[] roles) where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization().AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var spaces = http.RequestServices.GetRequiredService<SpaceService>();
            var allowed = http.User.GetUserId() is { } userId
                          && Guid.TryParse(http.GetRouteValue("orgId")?.ToString(), out var orgId)
                          && await spaces.HasRoleAsync(orgId, userId, roles);
            return allowed
                ? await next(context)
                : Results.Json(new { message = roles.Contains(OrganizationRole.Manager)
                        ? "Cette action est réservée au responsable et aux gestionnaires de l'établissement."
                        : "Cette action est réservée au responsable de l'établissement." },
                    statusCode: StatusCodes.Status403Forbidden);
        });

    /// <summary>
    /// Réserve un groupe d'endpoints aux administrateurs, vérifiés EN BASE à chaque appel et non d'après le jeton :
    /// un droit retiré prend effet immédiatement, un droit donné aussi, sans attendre une reconnexion.
    /// </summary>
    public static TBuilder RequireAdmin<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization().AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var db = http.RequestServices.GetRequiredService<UserContext>();
            var user = await db.CurrentUserAsync(http.User);
            return user is { IsAdmin: true }
                ? await next(context)
                : Results.Json(new { message = "Cette action est réservée aux administrateurs." }, statusCode: StatusCodes.Status403Forbidden);
        });
}
