using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using User.Data;
using User.DTOs;
using User.Helper;
using User.Model;
using User.Service;
using GPOE26.Workspaces.Abstractions;

namespace User.Endpoints;

public static class SubscriptionEndpoints
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/subscriptions")
            .WithTags("Abonnements")
            .RequireAuthorization()
            .RequireCurrentWorkspaceMembership();

        // ── GET /subscriptions/me ─────────────────────────────────────────────────
        // Droit Premium courant + abonnements payés par l'utilisateur (avec la clé familiale à partager).
        group.MapGet("/me", async (ClaimsPrincipal principal, UserContext db, SubscriptionService subs) =>
        {
            var userId = principal.GetUserId()!.Value;
            var owned = await db.Subscriptions
                .Where(s => s.OwnerUserId == userId)
                .OrderByDescending(s => s.CreatedAt)
                .ToListAsync();
            var ids = owned.Select(s => s.Id).ToList();
            var keys = await db.SubscriptionKeys.Where(k => ids.Contains(k.SubscriptionId)).ToListAsync();

            return Results.Ok(new MySubscriptionsDto(
                await subs.GetEntitlementAsync(userId),
                owned.Select(s => new SubscriptionDto(s, keys.Where(k => k.SubscriptionId == s.Id))).ToList(),
                subs.SimulatePayments));
        })
        .WithSummary("Mon accès Premium et mes abonnements")
        .Produces<MySubscriptionsDto>();

        // ── POST /subscriptions/redeem ────────────────────────────────────────────
        // Clé familiale (élève) ou clé d'établissement / d'institution (enseignant, élève).
        group.MapPost("/redeem", async (RedeemKeyRequest req, ClaimsPrincipal principal, UserContext db, SubscriptionService subs) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();

            var error = await subs.RedeemAsync(user, req.Code, principal.GetWorkspaceContext());
            return error switch
            {
                RedeemError.None => Results.Ok(await subs.GetEntitlementAsync(user.Id)),
                RedeemError.NotFound => Results.NotFound(new { message = SubscriptionService.Message(error) }),
                _ => Results.BadRequest(new { message = SubscriptionService.Message(error) })
            };
        })
        .WithSummary("Activer une clé d'abonnement")
        .Produces<Entitlement>()
        .Produces(400)
        .Produces(404);

        // ── POST /subscriptions/checkout ──────────────────────────────────────────
        // Crée l'abonnement en attente de paiement (modèle Payeur & Places, lot P4).
        // Aucun filtrage par rôle global : autorisé d'après les casquettes et l'espace actif.
        group.MapPost("/checkout", async (
            CheckoutRequest req,
            ClaimsPrincipal principal,
            UserContext db,
            SubscriptionService subs,
            WorkspaceService workspaces,
            CancellationToken cancellationToken) =>
        {
            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();

            var workspace = principal.GetWorkspaceContext();
            var hats = principal.EffectiveHats();
            if (!SubscriptionService.CanPurchase(req.Plan, hats, workspace))
                return Results.BadRequest(new { message = "Cette formule n'est pas disponible dans votre espace actif." });

            var sub = new Subscription
            {
                Plan = req.Plan,
                Period = req.Period,
                OwnerUserId = user.Id,
                Seats = req.Plan == SubscriptionPlan.Family ? subs.FamilySeats : 1
            };
            db.Subscriptions.Add(sub);
            await db.SaveChangesAsync(cancellationToken);
            if (req.Plan == SubscriptionPlan.Family)
                await workspaces.EnsureFamilyWorkspaceAsync(user.Id, cancellationToken: cancellationToken);
            return Results.Accepted($"/subscriptions/me", new SubscriptionDto(sub, []));
        })
        .WithSummary("Souscrire (en attente de paiement)")
        .Produces<SubscriptionDto>(202)
        .Produces(400);

        // ── POST /subscriptions/simulate-payment ──────────────────────────────────
        // Tant qu'aucun moyen de paiement réel n'est branché : le « paiement » délivre une clé.
        // Désactivé par défaut (Subscriptions:SimulatePayments) : n'existe qu'en développement.
        group.MapPost("/simulate-payment", async (SimulatePaymentRequest req, ClaimsPrincipal principal, UserContext db,
            SubscriptionService subs, PlanCatalogClient catalog) =>
        {
            if (!subs.SimulatePayments) return Results.NotFound();

            var user = await db.CurrentUserAsync(principal);
            if (user is null) return Results.Unauthorized();
            var workspace = principal.GetWorkspaceContext();
            if (!SubscriptionService.CanPurchase(req.Plan, principal.EffectiveHats(), workspace))
                return Results.BadRequest(new { message = "Cette formule n'est pas disponible dans votre espace actif." });

            var code = SubscriptionService.PlanCode(req.Plan);
            var seats = (await catalog.GetAsync()).FirstOrDefault(p => p.Code == code)?.Seats ?? 1;

            // Seule la formule familiale reste rattachée au payeur : les autres ne s'activent qu'avec la clé
            var sub = new Subscription
            {
                Plan = req.Plan,
                Period = req.Period,
                OwnerUserId = req.Plan == SubscriptionPlan.Family ? user.Id : null,
                Seats = seats
            };
            db.Subscriptions.Add(sub);
            var key = await subs.ActivateAsync(sub, alwaysIssueKey: true);

            return Results.Ok(new SimulatedPaymentDto(key!.Code, sub.Plan, sub.Period, req.Provider ?? "Simulation", sub.Seats, sub.EndsAt));
        })
        .WithSummary("Paiement simulé : délivre une clé d'abonnement (développement uniquement)")
        .Produces<SimulatedPaymentDto>()
        .Produces(400)
        .Produces(404);

        // ── Gestion des places par le payeur (lot P4 : SubscriptionSeats) ─────────
        group.MapGet("/{id:guid}/seats", async (Guid id, ClaimsPrincipal principal, SubscriptionService subs, CancellationToken ct) =>
        {
            var payerId = principal.GetUserId()!.Value;
            var seats = await subs.ListSeatsAsync(id, payerId, ct);
            return seats is null ? Results.NotFound() : Results.Ok(seats);
        })
        .WithSummary("Places attribuées sur un abonnement dont je suis le payeur")
        .Produces<List<SubscriptionSeatDto>>()
        .Produces(404);

        group.MapPost("/{id:guid}/seats", async (Guid id, AssignSeatRequest req, ClaimsPrincipal principal, SubscriptionService subs, CancellationToken ct) =>
        {
            var payerId = principal.GetUserId()!.Value;
            var result = await subs.AssignSeatAsync(id, payerId, req.UserId, ct);
            return result.Error switch
            {
                SeatError.None => Results.Ok(result.Seat),
                SeatError.NotFound => Results.NotFound(new { message = SubscriptionService.SeatMessage(result.Error) }),
                SeatError.Forbidden => Results.Forbid(),
                _ => Results.BadRequest(new { message = SubscriptionService.SeatMessage(result.Error) })
            };
        })
        .WithSummary("Attribuer une place d'abonnement à un bénéficiaire sans clé partagée")
        .Produces<SubscriptionSeatDto>()
        .Produces(400)
        .Produces(403)
        .Produces(404);

        group.MapDelete("/{id:guid}/seats/{userId:guid}", async (Guid id, Guid userId, ClaimsPrincipal principal, SubscriptionService subs, CancellationToken ct) =>
        {
            var payerId = principal.GetUserId()!.Value;
            var error = await subs.RevokeSeatAsync(id, payerId, userId, ct);
            return error switch
            {
                SeatError.None => Results.NoContent(),
                SeatError.NotFound => Results.NotFound(new { message = SubscriptionService.SeatMessage(error) }),
                SeatError.Forbidden => Results.Forbid(),
                _ => Results.BadRequest(new { message = SubscriptionService.SeatMessage(error) })
            };
        })
        .WithSummary("Reprendre une place attribuée sur un abonnement")
        .Produces(204)
        .Produces(403)
        .Produces(404);

        // ── POST /subscriptions/trial ─────────────────────────────────────────────
        group.MapPost("/trial", async (ClaimsPrincipal principal, UserContext db, SubscriptionService subs) =>
        {
            var userId = principal.GetUserId()!.Value;
            if (await subs.HasHadTrialAsync(userId))
                return Results.Conflict(new { message = "La période d'essai a déjà été utilisée." });

            var trial = await subs.StartTrialAsync(userId, SubscriptionPlan.Teacher);
            return Results.Ok(new SubscriptionDto(trial, []));
        })
        .RequireUserWorkspaceRoles(WorkspaceRole.Instructor, WorkspaceRole.Owner, WorkspaceRole.Admin)
        .WithSummary("Démarrer l'essai gratuit formateur")
        .Produces<SubscriptionDto>()
        .Produces(409);
    }
}

public sealed record AssignSeatRequest(Guid UserId);
