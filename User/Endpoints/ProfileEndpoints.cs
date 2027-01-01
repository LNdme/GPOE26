using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using User.Data;
using User.DTOs;
using User.Model;
using User.Service;

namespace User.Endpoints;

/// <summary>
/// Modification du profil depuis la page « Mon profil ». Chaque rôle ne modifie que ce qui le concerne :
/// le rôle, l'e-mail, l'établissement et les droits d'édition du site restent hors de portée.
/// Les champs absents ou null conservent leur valeur.
/// </summary>
public record EditProfileRequest(
    string? Username,
    string? Language = null,
    // Élève
    string? Level = null,
    string? Filiere = null,
    SchoolSubSystem? SubSystem = null,
    string? ExamTarget = null,
    DateOnly? ExamDate = null,
    List<string>? FocusSubjects = null,
    int? DailyStudyMinutes = null,
    // Enseignant
    string? Specialite = null,
    List<string>? TeachingSubjects = null,
    TeachingContext? TeachingContext = null,
    // Contexte d'apprentissage (lot B1) : pays, fuseau, échelle et système pour tous ; tranche et objectif pour l'élève
    string? Country = null,
    string? EducationSystem = null,
    string? TimeZone = null,
    GradeScale? GradeScale = null,
    LevelBand? LevelBand = null,
    LearningGoal? Goal = null,
    // Lot J3 (choix T3) : année de naissance facultative ; 0 l'efface
    int? BirthYear = null,
    List<string>? RecommendationDocumentTypes = null,
    List<string>? RecommendationInterests = null,
    bool? RecommendationHistoryEnabled = null);

public record ChangePasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>Premier mot de passe, après une connexion avec un code personnel.</summary>
public record FirstPasswordRequest(string NewPassword);

public static class ProfileRules
{
    public const int MinPasswordLength = 8;
    private const int MaxListItems = 12;
    private static readonly HashSet<string> AllowedRecommendationDocumentTypes =
        new(["article", "journal", "blog", "essay", "book", "memoir"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Applique la demande au compte. Renvoie un message d'erreur, ou null si tout est valide.</summary>
    public static string? Apply(AppUser user, EditProfileRequest req)
    {
        var username = req.Username?.Trim();
        if (username is not null && username.Length is < 3 or > 64)
            return "Le nom affiché doit contenir entre 3 et 64 caractères.";
        if (req.Language is { } lang && lang is not ("fr" or "en" or "es"))
            return "Langue inconnue : choisissez le français, l'anglais ou l'espagnol.";
        if (req.DailyStudyMinutes is < 0 or > 600)
            return "Le temps d'étude quotidien doit être compris entre 0 et 600 minutes.";
        if (req.ExamTarget?.Trim().Length > 100 || req.Level?.Trim().Length > 64 ||
            req.Filiere?.Trim().Length > 64 || req.Specialite?.Trim().Length > 64)
            return "Un des champs est trop long.";

        var country = req.Country?.Trim().ToUpperInvariant();
        if (country is { Length: > 0 } && !LearningContextRules.IsCountryCode(country))
            return "Pays inconnu : choisissez-le dans la liste.";
        var timeZone = req.TimeZone?.Trim();
        if (timeZone is { Length: > 0 } && !LearningContextRules.IsTimeZone(timeZone))
            return "Fuseau horaire inconnu.";
        if (req.EducationSystem?.Trim().Length > 100)
            return "Un des champs est trop long.";
        if (req.BirthYear is { } year && year != 0 && (year < 1900 || year > DateTime.UtcNow.Year))
            return "Année de naissance invalide.";
        if (ValidatePreferenceList(req.RecommendationDocumentTypes, 32) is { } documentTypesError)
            return documentTypesError;
        if (req.RecommendationDocumentTypes?.Any(value => !AllowedRecommendationDocumentTypes.Contains(value.Trim())) == true)
            return "Type de document inconnu.";
        if (ValidatePreferenceList(req.RecommendationInterests, 80) is { } interestsError)
            return interestsError;

        if (username is { Length: > 0 }) user.Username = username;
        if (country is not null) user.Country = country.Length > 0 ? country : null;
        if (timeZone is not null) user.TimeZone = timeZone.Length > 0 ? timeZone : null;
        if (req.EducationSystem is not null) user.EducationSystem = Clean(req.EducationSystem);
        if (req.GradeScale is { } scale) user.GradeScale = scale;
        if (req.Language is { } language) user.Language = language;
        if (req.BirthYear is { } birthYear) user.BirthYear = birthYear == 0 ? null : birthYear;
        if (req.RecommendationDocumentTypes is not null)
            user.RecommendationDocumentTypes = CleanPreferenceList(req.RecommendationDocumentTypes);
        if (req.RecommendationInterests is not null)
            user.RecommendationInterests = CleanPreferenceList(req.RecommendationInterests);
        if (req.RecommendationHistoryEnabled is { } historyEnabled)
            user.RecommendationHistoryEnabled = historyEnabled;

        switch (user.Role)
        {
            case UserRole.Student:
                if (req.Level is not null) user.Level = Clean(req.Level);
                if (req.Filiere is not null) user.Filiere = Clean(req.Filiere);
                if (req.SubSystem is { } subSystem) user.SubSystem = subSystem;
                if (req.ExamTarget is not null) user.ExamTarget = Clean(req.ExamTarget);
                if (req.ExamDate is { } examDate) user.ExamDate = examDate;
                if (req.FocusSubjects is not null) user.FocusSubjects = CleanList(req.FocusSubjects);
                if (req.DailyStudyMinutes is { } minutes) user.DailyStudyMinutes = minutes;
                if (req.LevelBand is { } band) user.LevelBand = band;
                if (req.Goal is { } goal) user.LearningGoal = goal;
                break;
            case UserRole.Teacher:
                if (req.Specialite is not null) user.Specialite = Clean(req.Specialite);
                if (req.TeachingSubjects is not null) user.TeachingSubjects = CleanList(req.TeachingSubjects);
                if (req.TeachingContext is { } context) user.TeachingContext = context;
                break;
        }
        return null;
    }

    /// <summary>Vérifie le changement de mot de passe. Renvoie un message d'erreur, ou null si valide.</summary>
    public static string? CheckPasswordChange(AppUser user, ChangePasswordRequest req)
    {
        if (string.IsNullOrEmpty(req.CurrentPassword) || string.IsNullOrEmpty(user.PasswordHash) || !BCrypt.Net.BCrypt.Verify(req.CurrentPassword, user.PasswordHash))
            return "Le mot de passe actuel est incorrect.";
        if (string.IsNullOrEmpty(req.NewPassword) || req.NewPassword.Length < MinPasswordLength)
            return $"Le nouveau mot de passe doit contenir au moins {MinPasswordLength} caractères.";
        if (req.NewPassword == req.CurrentPassword)
            return "Le nouveau mot de passe doit être différent de l'actuel.";
        return null;
    }

    // Un champ vidé dans le formulaire efface la valeur
    private static string? Clean(string value) => value.Trim() is { Length: > 0 } v ? v : null;

    private static List<string> CleanList(IEnumerable<string> values) => values
        .Select(v => v.Trim())
        .Where(v => v.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(MaxListItems)
        .ToList();

    private static string? ValidatePreferenceList(IReadOnlyCollection<string>? values, int maxLength)
    {
        if (values is null) return null;
        if (values.Count > MaxListItems)
            return $"Les préférences de recommandation sont limitées à {MaxListItems} éléments.";
        if (values.Any(value => value is null || value.Trim().Length is 0 || value.Trim().Length > maxLength))
            return $"Chaque préférence doit contenir entre 1 et {maxLength} caractères.";
        if (values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count)
            return "Les préférences de recommandation ne peuvent pas contenir de doublons.";
        return null;
    }

    private static List<string> CleanPreferenceList(IEnumerable<string> values) =>
        values.Select(value => value.Trim()).ToList();
}

public static class ProfileEndpoints
{
    public static void MapProfileEndpoints(this IEndpointRouteBuilder app)
    {
        var me = app.MapGroup("/auth/me").WithTags("Profil").RequireAuthorization();

        // ── GET /auth/learning-context/presets ───────────────────────────────────
        // Pays proposés (échelle de notes, fuseau, systèmes et examens par défaut) : public, l'inscription en a besoin
        app.MapGet("/auth/learning-context/presets", () => Results.Ok(LearningContextRules.Presets))
            .WithTags("Profil")
            .AllowAnonymous()
            .WithSummary("Préréglages du contexte d'apprentissage, par pays")
            .Produces<IReadOnlyList<CountryPreset>>();

        // ── PUT /auth/me/profile ──────────────────────────────────────────────────
        me.MapPut("/profile", async (EditProfileRequest req, ClaimsPrincipal principal, UserContext db, ProfileService profiles) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();

            // Le nom affiché est unique (index en base) : un doublon donnait une erreur 500
            var username = req.Username?.Trim();
            if (username is { Length: > 0 } && username != user.Username
                && await db.AppUsers.AnyAsync(u => u.Username == username && u.Id != user.Id))
                return Results.Conflict(new { message = "Ce nom d'utilisateur est déjà pris." });

            if (ProfileRules.Apply(user, req) is { } error)
                return Results.BadRequest(new { message = error });

            if (req.RecommendationHistoryEnabled == false)
            {
                var interactions = await db.RecommendationInteractions
                    .Where(interaction => interaction.UserId == user.Id)
                    .ToListAsync();
                db.RecommendationInteractions.RemoveRange(interactions);
            }

            await db.SaveChangesAsync();
            return Results.Ok(await profiles.ProfileAsync(user));
        })
        .WithSummary("Modifier son profil (champs selon le rôle)")
        .Produces<UserProfileDto>()
        .Produces(400)
        .Produces(409);

        // ── POST /auth/me/password ────────────────────────────────────────────────
        me.MapPost("/password", async (ChangePasswordRequest req, ClaimsPrincipal principal, UserContext db) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();
            if (ProfileRules.CheckPasswordChange(user, req) is { } error)
                return Results.BadRequest(new { message = error });

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(req.NewPassword);
            user.MustChangePassword = false;
            await db.SaveChangesAsync();
            return Results.NoContent();
        })
        .WithSummary("Changer son mot de passe")
        .Produces(204)
        .Produces(400);

        // ── POST /auth/me/first-password ──────────────────────────────────────────
        // Après une connexion avec un code personnel (matricule), l'élève choisit son mot de passe :
        // il ne connaît pas d'« ancien » mot de passe. Refusé à tout autre compte.
        me.MapPost("/first-password", async (FirstPasswordRequest req, ClaimsPrincipal principal, UserContext db) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();
            if (!user.MustChangePassword)
                return Results.Conflict(new { message = "Votre mot de passe est déjà choisi : changez-le depuis votre profil." });
            if (string.IsNullOrEmpty(req.NewPassword) || req.NewPassword.Length < ProfileRules.MinPasswordLength)
                return Results.BadRequest(new { message = $"Le mot de passe doit contenir au moins {ProfileRules.MinPasswordLength} caractères." });

            user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(req.NewPassword);
            user.MustChangePassword = false;
            await db.SaveChangesAsync();
            return Results.NoContent();
        })
        .WithSummary("Choisir son mot de passe après une connexion avec un code personnel")
        .Produces(204)
        .Produces(400)
        .Produces(409);
    }
}
