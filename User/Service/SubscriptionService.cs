using Microsoft.EntityFrameworkCore;
using GPOE26.Workspaces.Abstractions;
using User.Data;
using User.Model;

namespace User.Service;

/// <summary>
/// Droit d'accès Premium d'un utilisateur, quelle qu'en soit l'origine. Plan, Until et Source décrivent la source
/// qui dure le plus longtemps ; Sources les détaille toutes (lot 11) ; Overlap signale un abonnement payé alors
/// qu'un établissement couvre déjà la personne.
/// </summary>
public record Entitlement(bool IsPremium, SubscriptionPlan? Plan, DateTime? Until, string? Source, List<EntitledFeature>? Features = null,
    List<EntitlementSource>? Sources = null, CoverageOverlap? Overlap = null);

/// <summary>
/// D'où vient un accès Premium : essai, formule Premium élève ou Enseignant (payée à la caisse, ou activée par
/// sa clé ELE-/ENS-, que délivre le paiement), formule Famille d'un parent, licence d'un établissement, ou formule
/// de l'enseignant indépendant qui suit l'élève.
/// </summary>
public enum EntitlementSourceKind { Trial, Personal, Family, School, Teacher }

/// <summary>Une source d'accès Premium. Label : nom de l'établissement, de l'espace de l'enseignant ou du parent payeur.</summary>
public record EntitlementSource(EntitlementSourceKind Kind, SubscriptionPlan Plan, DateTime Until, string? Label);

/// <summary>
/// Chevauchement (décision P5) : la personne paie (ou un parent paie pour elle) alors qu'un établissement ou
/// son enseignant la couvre déjà. Rien n'est coupé : on la prévient, et le payeur peut ne pas renouveler.
/// PaidBy : le parent payeur d'une formule Famille (vide si la personne paie elle-même).
/// </summary>
public record CoverageOverlap(string CoveredBy, DateTime CoveredUntil, EntitlementSourceKind PaidKind, DateTime PaidUntil, string? PaidBy);

/// <summary>Règles pures sur les sources d'un accès Premium (testées sans base).</summary>
public static class EntitlementRules
{
    public static bool IsCovering(EntitlementSourceKind kind) => kind is EntitlementSourceKind.School or EntitlementSourceKind.Teacher;
    public static bool IsPaid(EntitlementSourceKind kind) => kind is EntitlementSourceKind.Personal or EntitlementSourceKind.Family;

    /// <summary>
    /// Couverture par un établissement (la plus longue) en même temps qu'une formule payée (la plus longue), ou null.
    /// Un essai ne compte pas : personne ne paie pour rien.
    /// </summary>
    public static CoverageOverlap? Overlap(IEnumerable<EntitlementSource> sources)
    {
        var list = sources.ToList();
        var covering = list.Where(s => IsCovering(s.Kind)).MaxBy(s => s.Until);
        var paid = list.Where(s => IsPaid(s.Kind)).MaxBy(s => s.Until);
        return covering is null || paid is null
            ? null
            : new CoverageOverlap(covering.Label ?? "votre établissement", covering.Until, paid.Kind, paid.Until,
                paid.Kind == EntitlementSourceKind.Family ? paid.Label : null);
    }

    /// <summary>
    /// Ancienne valeur de Source, gardée pour les écrans : trial, subscription, key (formule Famille) ou space.
    /// Une formule personnelle activée par sa clé donnait « key » ; elle donne maintenant « subscription ».
    /// </summary>
    public static string LegacySource(EntitlementSourceKind kind) => kind switch
    {
        EntitlementSourceKind.Trial => "trial",
        EntitlementSourceKind.Personal => "subscription",
        EntitlementSourceKind.Family => "key",
        _ => "space"
    };
}

/// <summary>Fonctionnalité accessible. Limit : quota mensuel, vide si illimité.</summary>
public record EntitledFeature(string Code, int? Limit);

public enum RedeemError
{
    None,
    NotFound,
    Revoked,
    Inactive,
    WrongRole,
    Full,
    /// <summary>Clé d'établissement (ETB-/ORG-) : remplacée par les codes personnels (lot 3).</summary>
    Replaced
}

/// <summary>
/// Logique métier des abonnements et des clés.
/// Un utilisateur est Premium s'il possède un abonnement individuel en cours
/// (StudentPremium, Teacher, essai) ou s'il a activé une clé dont l'abonnement est en cours.
/// </summary>
public class SubscriptionService(UserContext db, IConfiguration config, PlanCatalogClient catalog, WorkspaceService workspaces)
{
    public int TrialDays => config.GetValue("Subscriptions:TrialDays", 14);
    public int FamilySeats => config.GetValue("Subscriptions:FamilySeats", 3);

    /// <summary>Paiement simulé : uniquement en développement, tant qu'aucun moyen de paiement réel n'est branché.</summary>
    public bool SimulatePayments => config.GetValue("Subscriptions:SimulatePayments", false);

    public static string PlanCode(SubscriptionPlan plan) => plan switch
    {
        SubscriptionPlan.StudentPremium => "student-premium",
        SubscriptionPlan.Family => "family",
        SubscriptionPlan.Teacher => "teacher",
        _ => "organization-license"
    };

    /// <summary>
    /// Règle par casquettes (lot P3c) : les fonctionnalités d'apprentissage (tuteur, quiz, Explorer, cours)
    /// sont ouvertes à toute personne ; les outils de gestion/correction demandent la casquette correspondante.
    /// </summary>
    public static bool FeatureAllowedFor(string code, IReadOnlyCollection<string> hats) => code switch
    {
        "teacher-agent" or "ai-grading" => hats.Contains(HatRules.Teacher) || hats.Contains(HatRules.Manager),
        "family-view" => hats.Contains(HatRules.Guardian) || hats.Contains(HatRules.Payer),
        _ => true
    };

    /// <summary>Compatibilité rôle unique : délègue aux casquettes déduites du rôle.</summary>
    public static bool FeatureAllowedFor(string code, UserRole role) =>
        FeatureAllowedFor(code, HatRules.FromRole(role));

    /// <summary>
    /// Fonctionnalités cumulées : formule gratuite + abonnements en cours, filtrées par casquettes.
    /// Un accès illimité l'emporte sur un quota.
    /// </summary>
    public static List<EntitledFeature> MergeFeatures(IEnumerable<PlanRef> catalog, IEnumerable<SubscriptionPlan> current, IReadOnlyCollection<string> hats)
    {
        var codes = current.Select(PlanCode).Append("free").ToHashSet();
        return catalog.Where(p => codes.Contains(p.Code))
            .SelectMany(p => p.Features)
            .Where(f => FeatureAllowedFor(f.Code, hats))
            .GroupBy(f => f.Code)
            .Select(g => new EntitledFeature(g.Key, g.Any(f => f.Limit is null) ? null : g.Max(f => f.Limit)))
            .ToList();
    }

    /// <summary>
    /// Fonctionnalités cumulées : formule gratuite + abonnements en cours, filtrées par rôle (null : sans filtre).
    /// Un accès illimité l'emporte sur un quota.
    /// </summary>
    public static List<EntitledFeature> MergeFeatures(IEnumerable<PlanRef> catalog, IEnumerable<SubscriptionPlan> current, UserRole? role = null)
    {
        var codes = current.Select(PlanCode).Append("free").ToHashSet();
        return catalog.Where(p => codes.Contains(p.Code))
            .SelectMany(p => p.Features)
            .Where(f => role is not { } r || FeatureAllowedFor(f.Code, r))
            .GroupBy(f => f.Code)
            .Select(g => new EntitledFeature(g.Key, g.Any(f => f.Limit is null) ? null : g.Max(f => f.Limit)))
            .ToList();
    }

    /// <summary>Quelles casquettes permettent d'activer une clé de cette formule ? (lot P3c)</summary>
    public static bool CanRedeem(SubscriptionPlan plan, IReadOnlyCollection<string> hats) => plan switch
    {
        SubscriptionPlan.StudentPremium => hats.Contains(HatRules.Learner),
        SubscriptionPlan.Family => hats.Contains(HatRules.Learner),
        SubscriptionPlan.Teacher => hats.Contains(HatRules.Teacher) || hats.Contains(HatRules.Manager),
        SubscriptionPlan.OrganizationLicense => hats.Contains(HatRules.Learner) || hats.Contains(HatRules.Teacher) || hats.Contains(HatRules.Manager),
        _ => false
    };

    /// <summary>Quel rôle peut activer une clé de cette formule ? (rétrocompatibilité)</summary>
    public static bool CanRedeem(SubscriptionPlan plan, UserRole role) => plan switch
    {
        SubscriptionPlan.StudentPremium => role == UserRole.Student,
        SubscriptionPlan.Teacher => role == UserRole.Teacher,
        SubscriptionPlan.Family => role == UserRole.Student,
        SubscriptionPlan.OrganizationLicense => role is UserRole.Teacher or UserRole.Student,
        _ => false
    };

    /// <summary>
    /// Quelles casquettes / rôles d'espace permettent de souscrire cette formule ? (lot P3c + P4)
    /// Aucune catégorisation globale : tout apprenant peut souscrire une formule personnelle, un payeur/tuteur
    /// une formule Famille, un formateur/gestionnaire une formule Enseignant ou Organisation.
    /// </summary>
    public static bool CanPurchase(SubscriptionPlan plan, IReadOnlyCollection<string> hats, WorkspaceTokenContext? workspace = null) => plan switch
    {
        SubscriptionPlan.StudentPremium =>
            hats.Contains(HatRules.Learner) || (workspace?.HasAnyRole(WorkspaceRoles.Learner) ?? false),
        SubscriptionPlan.Family =>
            hats.Contains(HatRules.Guardian) || hats.Contains(HatRules.Payer)
            || (workspace is { Kind: WorkspaceKinds.Family } && workspace.HasAnyRole(WorkspaceRoles.Guardian, WorkspaceRoles.Owner)),
        SubscriptionPlan.Teacher =>
            hats.Contains(HatRules.Teacher) || hats.Contains(HatRules.Manager)
            || (workspace?.HasAnyRole(WorkspaceRoles.Instructor, WorkspaceRoles.Owner, WorkspaceRoles.Admin) ?? false),
        SubscriptionPlan.OrganizationLicense =>
            hats.Contains(HatRules.Teacher) || hats.Contains(HatRules.Manager)
            || (workspace is { Kind: WorkspaceKinds.Organization } && workspace.HasAnyRole(WorkspaceRoles.Owner, WorkspaceRoles.Admin, WorkspaceRoles.Instructor)),
        _ => false
    };

    /// <summary>Quel rôle peut souscrire cette formule (rétrocompatibilité) ?</summary>
    public static bool CanPurchase(SubscriptionPlan plan, UserRole role) => (plan, role) switch
    {
        (SubscriptionPlan.StudentPremium, UserRole.Student) => true,
        (SubscriptionPlan.Family, UserRole.Parent) => true,
        (SubscriptionPlan.Teacher, UserRole.Teacher) => true,
        (SubscriptionPlan.OrganizationLicense, UserRole.Teacher) => true,
        _ => false
    };

    public async Task<Entitlement> GetEntitlementAsync(Guid userId)
    {
        var now = DateTime.UtcNow;
        var active = new[] { SubscriptionStatus.Active, SubscriptionStatus.Trial };

        var own = (await db.Subscriptions
            .Where(s => s.OwnerUserId == userId
                        && (s.Plan == SubscriptionPlan.StudentPremium || s.Plan == SubscriptionPlan.Teacher || s.Plan == SubscriptionPlan.Family)
                        && active.Contains(s.Status) && s.EndsAt > now)
            .ToListAsync())
            .Select(s => new EntitlementSource(s.Status == SubscriptionStatus.Trial ? EntitlementSourceKind.Trial : EntitlementSourceKind.Personal,
                s.Plan, s.EndsAt!.Value, null));

        // Places attribuées directement (lot P4 : SubscriptionSeats), hors abonnements déjà comptés dans own
        var viaSeat = (await db.SubscriptionSeats
            .Where(seat => seat.UserId == userId && seat.RevokedAt == null)
            .Select(seat => seat.Subscription)
            .Where(s => active.Contains(s.Status) && s.EndsAt > now && s.OwnerUserId != userId)
            .Select(s => new
            {
                s.Plan,
                s.EndsAt,
                Payer = db.AppUsers.Where(u => u.Id == s.OwnerUserId).Select(u => u.Username).FirstOrDefault(),
                Organization = db.Organizations.Where(o => o.Id == s.OrganizationId).Select(o => o.Name).FirstOrDefault(),
            })
            .ToListAsync())
            .Select(s => s.Plan switch
            {
                SubscriptionPlan.Family => new EntitlementSource(EntitlementSourceKind.Family, s.Plan, s.EndsAt!.Value, s.Payer),
                SubscriptionPlan.OrganizationLicense => new EntitlementSource(EntitlementSourceKind.School, s.Plan, s.EndsAt!.Value, s.Organization),
                _ => new EntitlementSource(EntitlementSourceKind.Personal, s.Plan, s.EndsAt!.Value, s.Payer),
            });

        // Clés activées : formule Famille d'un parent, ancienne clé d'établissement, ou formule personnelle (sa clé
        // ELE-/ENS- est ce que délivre le paiement). Un abonnement déjà compté comme le sien n'est pas compté deux fois.
        var viaKey = (await db.KeyRedemptions
            .Where(r => r.UserId == userId && !r.Key.IsRevoked)
            .Select(r => r.Key.Subscription)
            .Where(s => active.Contains(s.Status) && s.EndsAt > now && s.OwnerUserId != userId)
            .Select(s => new
            {
                s.Plan,
                s.EndsAt,
                Payer = db.AppUsers.Where(u => u.Id == s.OwnerUserId).Select(u => u.Username).FirstOrDefault(),
                Organization = db.Organizations.Where(o => o.Id == s.OrganizationId).Select(o => o.Name).FirstOrDefault(),
            })
            .ToListAsync())
            .Select(s => s.Plan switch
            {
                SubscriptionPlan.Family => new EntitlementSource(EntitlementSourceKind.Family, s.Plan, s.EndsAt!.Value, s.Payer),
                SubscriptionPlan.OrganizationLicense => new EntitlementSource(EntitlementSourceKind.School, s.Plan, s.EndsAt!.Value, s.Organization),
                _ => new EntitlementSource(EntitlementSourceKind.Personal, s.Plan, s.EndsAt!.Value, null),
            });

        var hats = await ResolveEffectiveHatsAsync(userId);
        var sources = own.Concat(viaSeat).Concat(viaKey).Concat(await SpaceSourcesAsync(userId, now)).ToList();
        var features = MergeFeatures(await catalog.GetAsync(), sources.Select(s => s.Plan), hats);
        var best = sources.MaxBy(s => s.Until);
        if (best is null) return new Entitlement(false, null, null, null, features, []);

        return new Entitlement(true, best.Plan, best.Until, EntitlementRules.LegacySource(best.Kind), features,
            sources.OrderByDescending(s => s.Until).ToList(), EntitlementRules.Overlap(sources));
    }

    private async Task<IReadOnlyList<string>> ResolveEffectiveHatsAsync(Guid userId)
    {
        var role = await db.AppUsers.Where(u => u.Id == userId).Select(u => (UserRole?)u.Role).FirstOrDefaultAsync()
            ?? UserRole.Student;
        var followsChild = await db.ParentChildLinks.AnyAsync(l => l.ParentId == userId && l.Status == LinkStatus.Active);
        var orgRoles = await db.OrganizationMembers
            .Where(m => m.UserId == userId && m.Status == MemberStatus.Active)
            .Select(m => m.Role)
            .ToListAsync();
        var wsRoles = await db.WorkspaceMemberships
            .Where(m => m.UserId == userId && m.Status == WorkspaceMembershipStatus.Active)
            .SelectMany(m => m.RoleGrants.Select(g => new { m.Workspace.Kind, g.Role }))
            .ToListAsync();
        var paysForFamily = await db.Subscriptions.AnyAsync(s => s.OwnerUserId == userId && s.Plan == SubscriptionPlan.Family
            && (s.Status == SubscriptionStatus.PendingPayment || ((s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Trial) && s.EndsAt > DateTime.UtcNow)));

        return HatRules.Compute(role, new HatRules.Facts(
            FollowsChild: followsChild || wsRoles.Any(r => r.Kind == WorkspaceKind.Family && r.Role == WorkspaceRole.Guardian),
            TeachesInSpace: orgRoles.Contains(OrganizationRole.Teacher) || wsRoles.Any(r => r.Role == WorkspaceRole.Instructor),
            ManagesSpace: orgRoles.Any(r => r is OrganizationRole.Owner or OrganizationRole.Manager)
                || wsRoles.Any(r => r.Kind == WorkspaceKind.Organization && r.Role is WorkspaceRole.Owner or WorkspaceRole.Admin),
            PaysForFamily: paysForFamily));
    }

    /// <summary>
    /// Accès donné par un espace (docs/PLAN-ETABLISSEMENT.md, lot 3) :
    /// - élève activé sur la liste d'un établissement, ou enseignant / gestionnaire de cet établissement : sa licence en cours ;
    /// - élève activé chez un enseignant indépendant : l'équivalent Premium élève, tant que la formule Enseignant
    ///   de cet enseignant est en cours (elle inclut ses élèves, Q1).
    /// </summary>
    private async Task<List<EntitlementSource>> SpaceSourcesAsync(Guid userId, DateTime now)
    {
        var active = new[] { SubscriptionStatus.Active, SubscriptionStatus.Trial };
        var studentOf = db.OrganizationStudents.Where(s => s.UserId == userId && s.Status == StudentStatus.Active).Select(s => s.OrganizationId);
        var memberOf = db.OrganizationMembers.Where(m => m.UserId == userId && m.Status == MemberStatus.Active).Select(m => m.OrganizationId);

        var licenses = await db.Subscriptions
            .Where(s => s.Plan == SubscriptionPlan.OrganizationLicense && s.OrganizationId != null
                        && (studentOf.Contains(s.OrganizationId.Value) || memberOf.Contains(s.OrganizationId.Value))
                        && active.Contains(s.Status) && s.EndsAt > now)
            .Select(s => new { s.Plan, s.EndsAt, Name = db.Organizations.Where(o => o.Id == s.OrganizationId).Select(o => o.Name).FirstOrDefault() })
            .ToListAsync();

        // Enseignants indépendants dont l'élève est sur la liste (avec le nom de leur espace), et leur formule Enseignant en cours
        var owners = await db.OrganizationMembers
            .Where(m => m.Role == OrganizationRole.Owner && m.Status == MemberStatus.Active && studentOf.Contains(m.OrganizationId)
                        && db.Organizations.Any(o => o.Id == m.OrganizationId && o.Type == OrganizationType.Independent))
            .Select(m => new { m.UserId, Name = db.Organizations.Where(o => o.Id == m.OrganizationId).Select(o => o.Name).FirstOrDefault() })
            .ToListAsync();
        var ownerIds = owners.Select(o => o.UserId).ToList();
        var teacherPlans = ownerIds.Count == 0 ? [] : await db.Subscriptions
            .Where(s => s.Plan == SubscriptionPlan.Teacher && active.Contains(s.Status) && s.EndsAt > now
                        && ((s.OwnerUserId != null && ownerIds.Contains(s.OwnerUserId.Value))
                            || db.KeyRedemptions.Any(r => r.Key.SubscriptionId == s.Id && !r.Key.IsRevoked && ownerIds.Contains(r.UserId))))
            .Select(s => new
            {
                s.EndsAt,
                Owner = s.OwnerUserId ?? db.KeyRedemptions
                    .Where(r => r.Key.SubscriptionId == s.Id && !r.Key.IsRevoked && ownerIds.Contains(r.UserId))
                    .Select(r => (Guid?)r.UserId).FirstOrDefault(),
            })
            .ToListAsync();

        // La formule de l'enseignant vaut, pour ses élèves, l'équivalent du Premium élève
        return licenses.Select(l => new EntitlementSource(EntitlementSourceKind.School, l.Plan, l.EndsAt!.Value, l.Name))
            .Concat(teacherPlans.Select(t => new EntitlementSource(EntitlementSourceKind.Teacher, SubscriptionPlan.StudentPremium,
                t.EndsAt!.Value, owners.FirstOrDefault(o => o.UserId == t.Owner)?.Name)))
            .ToList();
    }

    /// <summary>
    /// Vérifie qu'une clé peut être activée par ce rôle, sans rien modifier.
    /// Utilisé à l'inscription pour refuser la création du compte si la clé est invalide.
    /// </summary>
    public async Task<(RedeemError Error, SubscriptionKey? Key)> CheckKeyAsync(string code, UserRole role)
        => await CheckKeyAsync(code, plan => CanRedeem(plan, role));

    private async Task<(RedeemError Error, SubscriptionKey? Key)> CheckKeyAsync(
        string code,
        Func<SubscriptionPlan, bool> isRoleAllowed)
    {
        var normalized = CodeGenerator.Normalize(code);
        var key = await db.SubscriptionKeys
            .Include(k => k.Subscription)
            .FirstOrDefaultAsync(k => k.Code == normalized);

        if (key is null) return (RedeemError.NotFound, null);
        if (key.IsRevoked)
            return (key.Subscription is { Plan: SubscriptionPlan.OrganizationLicense, OrganizationId: not null } ? RedeemError.Replaced : RedeemError.Revoked, key);
        if (!key.Subscription.IsCurrent(DateTime.UtcNow)) return (RedeemError.Inactive, key);

        if (!isRoleAllowed(key.Subscription.Plan)) return (RedeemError.WrongRole, key);
        if (key.UsedCount >= key.MaxUses) return (RedeemError.Full, key);

        return (RedeemError.None, key);
    }

    /// <summary>
    /// Active une clé pour un utilisateur. Idempotent : réactiver une clé déjà activée ne consomme pas de place.
    /// La place est réservée par un UPDATE conditionnel pour éviter de dépasser MaxUses en cas d'activations simultanées.
    /// </summary>
    public async Task<RedeemError> RedeemAsync(
        AppUser user,
        string code,
        WorkspaceTokenContext? activeWorkspace = null)
    {
        var roles = activeWorkspace?.Roles ??
            (await db.WorkspaceMemberships
                .Where(membership =>
                    membership.UserId == user.Id &&
                    membership.Status == WorkspaceMembershipStatus.Active)
                .SelectMany(membership => membership.RoleGrants)
                .Select(grant => grant.Role)
                .ToListAsync())
            .Select(role => role.ToString())
            .ToHashSet(StringComparer.Ordinal);
        var hats = await ResolveEffectiveHatsAsync(user.Id);
        // Validation par casquettes (lot P3c) + rôle dans l'espace actif (sans filtrage par catégorie utilisateur figée)
        var (error, key) = await CheckKeyAsync(code, plan => CanRedeem(plan, hats) && plan switch
        {
            SubscriptionPlan.Family => roles.Contains(WorkspaceRoles.Learner) || hats.Contains(HatRules.Learner),
            SubscriptionPlan.OrganizationLicense =>
                roles.Contains(WorkspaceRoles.Learner) ||
                roles.Contains(WorkspaceRoles.Instructor) ||
                roles.Contains(WorkspaceRoles.Owner) ||
                roles.Contains(WorkspaceRoles.Admin) ||
                hats.Contains(HatRules.Learner),
            _ => true
        });
        if (key is not null && await db.KeyRedemptions.AnyAsync(r => r.KeyId == key.Id && r.UserId == user.Id))
        {
            if (key.Subscription.OrganizationId is { } existingOrganizationId)
                await workspaces.EnsureOrganizationMembershipAsync(user, existingOrganizationId);
            return RedeemError.None;
        }
        if (error != RedeemError.None) return error;

        var reserved = await db.SubscriptionKeys
            .Where(k => k.Id == key!.Id && k.UsedCount < k.MaxUses)
            .ExecuteUpdateAsync(s => s.SetProperty(k => k.UsedCount, k => k.UsedCount + 1));
        if (reserved == 0) return RedeemError.Full;

        db.KeyRedemptions.Add(new KeyRedemption { KeyId = key!.Id, UserId = user.Id });


        await db.SaveChangesAsync();
        if (key.Subscription.OrganizationId is { } organizationId)
            await workspaces.EnsureOrganizationMembershipAsync(user, organizationId);
        return RedeemError.None;
    }

    /// <summary>
    /// Attribue à un enfant une place de l'abonnement familial en cours du parent, s'il en reste (lot P4 :
    /// privilégie l'attribution directe dans SubscriptionSeats, puis retombe sur une clé si existante).
    /// </summary>
    public async Task<bool> TryAssignFamilySeatAsync(Guid parentId, AppUser child)
    {
        var now = DateTime.UtcNow;
        var familySubs = await db.Subscriptions
            .Where(s => s.OwnerUserId == parentId
                        && s.Plan == SubscriptionPlan.Family
                        && s.Status == SubscriptionStatus.Active
                        && s.EndsAt > now)
            .OrderByDescending(s => s.EndsAt)
            .ToListAsync();

        foreach (var sub in familySubs)
        {
            var assigned = await AssignSeatAsync(sub.Id, parentId, child.Id);
            if (assigned.Error == SeatError.None)
                return true;
        }

        var keys = await db.SubscriptionKeys
            .Include(k => k.Subscription)
            .Where(k => k.Subscription.OwnerUserId == parentId
                        && k.Subscription.Plan == SubscriptionPlan.Family
                        && k.Subscription.Status == SubscriptionStatus.Active
                        && k.Subscription.EndsAt > now
                        && !k.IsRevoked && k.UsedCount < k.MaxUses)
            .ToListAsync();

        foreach (var key in keys)
            if (await RedeemAsync(child, key.Code) == RedeemError.None)
                return true;
        return false;
    }

    /// <summary>Liste les places (actives et reprises) d'un abonnement dont <paramref name="payerUserId"/> est le payeur.</summary>
    public async Task<List<SubscriptionSeatDto>?> ListSeatsAsync(Guid subscriptionId, Guid payerUserId, CancellationToken ct = default)
    {
        var sub = await db.Subscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (sub is null || sub.OwnerUserId != payerUserId)
            return null;

        return await db.SubscriptionSeats
            .AsNoTracking()
            .Where(seat => seat.SubscriptionId == subscriptionId)
            .OrderByDescending(seat => seat.RevokedAt == null)
            .ThenByDescending(seat => seat.AssignedAt)
            .Select(seat => new SubscriptionSeatDto(
                seat.Id,
                seat.SubscriptionId,
                seat.UserId,
                db.AppUsers.Where(u => u.Id == seat.UserId).Select(u => u.Username).FirstOrDefault() ?? "",
                seat.AssignedAt,
                seat.RevokedAt))
            .ToListAsync(ct);
    }

    /// <summary>
    /// Attribue directement une place d'un abonnement actif à un bénéficiaire (lot P4).
    /// Idempotent : si la personne occupe déjà une place active sur cet abonnement, retourne la place existante.
    /// </summary>
    public async Task<(SeatError Error, SubscriptionSeatDto? Seat)> AssignSeatAsync(
        Guid subscriptionId,
        Guid payerUserId,
        Guid beneficiaryUserId,
        CancellationToken ct = default)
    {
        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (sub is null) return (SeatError.NotFound, null);
        if (sub.OwnerUserId != payerUserId) return (SeatError.Forbidden, null);
        if (!sub.IsCurrent(DateTime.UtcNow)) return (SeatError.Inactive, null);

        var beneficiary = await db.AppUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == beneficiaryUserId, ct);
        if (beneficiary is null) return (SeatError.BeneficiaryNotFound, null);

        var existing = await db.SubscriptionSeats
            .FirstOrDefaultAsync(s => s.SubscriptionId == subscriptionId && s.UserId == beneficiaryUserId && s.RevokedAt == null, ct);
        if (existing is not null)
            return (SeatError.None, new SubscriptionSeatDto(existing.Id, existing.SubscriptionId, existing.UserId, beneficiary.Username, existing.AssignedAt, existing.RevokedAt));

        var activeSeats = await db.SubscriptionSeats
            .CountAsync(s => s.SubscriptionId == subscriptionId && s.RevokedAt == null, ct);
        var activeKeyUses = await db.KeyRedemptions
            .CountAsync(r => r.Key.SubscriptionId == subscriptionId && !r.Key.IsRevoked
                && !db.SubscriptionSeats.Any(s => s.SubscriptionId == subscriptionId && s.UserId == r.UserId && s.RevokedAt == null), ct);

        if (activeSeats + activeKeyUses >= sub.Seats)
            return (SeatError.Full, null);

        var seat = new SubscriptionSeat
        {
            SubscriptionId = subscriptionId,
            UserId = beneficiaryUserId,
            AssignedByUserId = payerUserId,
            AssignedAt = DateTime.UtcNow
        };
        db.SubscriptionSeats.Add(seat);
        await db.SaveChangesAsync(ct);

        return (SeatError.None, new SubscriptionSeatDto(seat.Id, seat.SubscriptionId, seat.UserId, beneficiary.Username, seat.AssignedAt, seat.RevokedAt));
    }

    /// <summary>Reprend une place attribuée sur un abonnement (lot P4) : libère immédiatement la place pour un autre bénéficiaire.</summary>
    public async Task<SeatError> RevokeSeatAsync(Guid subscriptionId, Guid payerUserId, Guid beneficiaryUserId, CancellationToken ct = default)
    {
        var sub = await db.Subscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == subscriptionId, ct);
        if (sub is null) return SeatError.NotFound;
        if (sub.OwnerUserId != payerUserId) return SeatError.Forbidden;

        var seat = await db.SubscriptionSeats
            .FirstOrDefaultAsync(s => s.SubscriptionId == subscriptionId && s.UserId == beneficiaryUserId && s.RevokedAt == null, ct);
        if (seat is null) return SeatError.NotFound;

        seat.RevokedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return SeatError.None;
    }

    /// <summary>Supprime les abonnements « PendingPayment » orphelins de plus de 30 jours (lot P4).</summary>
    public async Task<int> CleanupStalePendingAsync(TimeSpan? maxAge = null, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - (maxAge ?? TimeSpan.FromDays(30));
        var stale = await db.Subscriptions
            .Where(s => s.Status == SubscriptionStatus.PendingPayment && s.CreatedAt < cutoff)
            .ToListAsync(ct);
        if (stale.Count == 0) return 0;

        db.Subscriptions.RemoveRange(stale);
        await db.SaveChangesAsync(ct);
        return stale.Count;
    }

    public async Task<Subscription> StartTrialAsync(Guid userId, SubscriptionPlan plan)
    {
        var now = DateTime.UtcNow;
        var trial = new Subscription
        {
            Plan = plan,
            Status = SubscriptionStatus.Trial,
            OwnerUserId = userId,
            StartsAt = now,
            EndsAt = now.AddDays(TrialDays)
        };
        db.Subscriptions.Add(trial);
        await db.SaveChangesAsync();
        return trial;
    }

    /// <summary>Un essai garde le statut Trial même après sa date de fin : un seul essai par compte.</summary>
    public Task<bool> HasHadTrialAsync(Guid userId) =>
        db.Subscriptions.AnyAsync(s => s.OwnerUserId == userId && s.Status == SubscriptionStatus.Trial);

    /// <summary>
    /// Active un abonnement (paiement confirmé) :
    /// - pour une formule personnelle (StudentPremium/Teacher) avec payeur, attribue directement sa place sans clé ;
    /// - génère la clé à partager pour les formules Family et OrganizationLicense (ou si alwaysIssueKey = true).
    /// </summary>
    public async Task<SubscriptionKey?> ActivateAsync(Subscription sub, int? months = null, bool alwaysIssueKey = false)
    {
        var now = DateTime.UtcNow;
        sub.Status = SubscriptionStatus.Active;
        sub.StartsAt = now;
        sub.EndsAt = now.AddMonths(months ?? (sub.Period == BillingPeriod.Yearly ? 12 : 1));

        // Lot P4 : un achat pour soi crée l'abonnement et la place d'un coup, sans clé obligatoire
        if (sub.OwnerUserId is { } payerId
            && sub.Plan is SubscriptionPlan.StudentPremium or SubscriptionPlan.Teacher
            && !await db.SubscriptionSeats.AnyAsync(s => s.SubscriptionId == sub.Id && s.UserId == payerId && s.RevokedAt == null))
        {
            db.SubscriptionSeats.Add(new SubscriptionSeat
            {
                SubscriptionId = sub.Id,
                UserId = payerId,
                AssignedByUserId = payerId,
                AssignedAt = now
            });
        }

        SubscriptionKey? key = null;
        // La licence d'un établissement n'a plus de clé partagée : ses élèves et enseignants reçoivent un code personnel.
        // Une licence sans établissement (paiement simulé) garde sa clé.
        if ((alwaysIssueKey || sub.Plan is SubscriptionPlan.Family
             || (sub.Plan == SubscriptionPlan.OrganizationLicense && sub.OrganizationId is null))
            && !await db.SubscriptionKeys.AnyAsync(k => k.SubscriptionId == sub.Id))
        {
            var prefix = sub.Plan switch
            {
                SubscriptionPlan.StudentPremium => "ELE",
                SubscriptionPlan.Teacher => "ENS",
                _ => "FAM"
            };
            if (sub.Plan == SubscriptionPlan.OrganizationLicense)
            {
                var org = await db.Organizations.FindAsync(sub.OrganizationId);
                prefix = org?.Type == OrganizationType.Institution ? "ORG" : "ETB";
            }
            key = new SubscriptionKey
            {
                Code = await UniqueKeyCodeAsync(prefix),
                SubscriptionId = sub.Id,
                MaxUses = sub.Seats
            };
            db.SubscriptionKeys.Add(key);
        }

        await db.SaveChangesAsync();
        return key;
    }

    private async Task<string> UniqueKeyCodeAsync(string prefix)
    {
        while (true)
        {
            var code = CodeGenerator.SubscriptionKey(prefix);
            if (!await db.SubscriptionKeys.AnyAsync(k => k.Code == code)) return code;
        }
    }

    public static string Message(RedeemError error) => error switch
    {
        RedeemError.NotFound => "Clé d'abonnement introuvable.",
        RedeemError.Revoked => "Cette clé a été révoquée.",
        RedeemError.Inactive => "L'abonnement lié à cette clé n'est pas actif.",
        RedeemError.WrongRole => "Cette clé ne peut pas être utilisée dans votre espace actuel.",
        RedeemError.Full => "Toutes les places de cette clé sont déjà utilisées.",
        RedeemError.Replaced => "Les clés d'établissement ne servent plus : demandez votre code personnel à votre établissement.",
        _ => ""
    };

    public static string SeatMessage(SeatError error) => error switch
    {
        SeatError.NotFound => "Abonnement ou place introuvable.",
        SeatError.Forbidden => "Seul le payeur de cet abonnement peut gérer ses places.",
        SeatError.Inactive => "Cet abonnement n'est pas actif.",
        SeatError.BeneficiaryNotFound => "Compte bénéficiaire introuvable.",
        SeatError.Full => "Toutes les places de cet abonnement sont déjà attribuées.",
        _ => ""
    };
}

public enum SeatError
{
    None,
    NotFound,
    Forbidden,
    Inactive,
    BeneficiaryNotFound,
    Full
}

public sealed record SubscriptionSeatDto(
    Guid Id,
    Guid SubscriptionId,
    Guid UserId,
    string Username,
    DateTime AssignedAt,
    DateTime? RevokedAt);
