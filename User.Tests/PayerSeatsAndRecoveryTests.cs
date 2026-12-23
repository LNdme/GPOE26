using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using User.Model;
using User.Service;

namespace User.Tests;

[Collection(nameof(PostgresCollection))]
public sealed class PayerSeatsAndRecoveryTests(PostgresFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Payer_can_assign_and_revoke_family_seats_and_stale_pending_is_cleaned()
    {
        await using var db = fixture.NewContext();
        var payer = PostgresFixture.NewUser("payer-p4", UserRole.Student);
        var learner1 = PostgresFixture.NewUser("benef-1", UserRole.Student);
        var learner2 = PostgresFixture.NewUser("benef-2", UserRole.Student);
        db.AppUsers.AddRange(payer, learner1, learner2);
        await db.SaveChangesAsync(Ct);

        var config = PostgresFixture.Config();
        var catalog = new PlanCatalogClient(new HttpClient(), new MemoryCache(new MemoryCacheOptions()), NullLogger<PlanCatalogClient>.Instance);
        var workspaces = new WorkspaceService(db);
        var subs = new SubscriptionService(db, config, catalog, workspaces);

        // Formule Famille avec 1 seule place pour tester la limite et la reprise
        var familySub = new Subscription
        {
            Plan = SubscriptionPlan.Family,
            Period = BillingPeriod.Monthly,
            OwnerUserId = payer.Id,
            Seats = 1
        };
        db.Subscriptions.Add(familySub);
        await subs.ActivateAsync(familySub);

        var first = await subs.AssignSeatAsync(familySub.Id, payer.Id, learner1.Id, Ct);
        Assert.Equal(SeatError.None, first.Error);
        Assert.NotNull(first.Seat);

        // Capacité atteinte
        var overflow = await subs.AssignSeatAsync(familySub.Id, payer.Id, learner2.Id, Ct);
        Assert.Equal(SeatError.Full, overflow.Error);

        // Reprise de la place puis réattribution à learner2
        var revoked = await subs.RevokeSeatAsync(familySub.Id, payer.Id, learner1.Id, Ct);
        Assert.Equal(SeatError.None, revoked);

        var reassigned = await subs.AssignSeatAsync(familySub.Id, payer.Id, learner2.Id, Ct);
        Assert.Equal(SeatError.None, reassigned.Error);

        // Nettoyage des PendingPayment > 30 jours
        var oldPending = new Subscription
        {
            Plan = SubscriptionPlan.StudentPremium,
            Status = SubscriptionStatus.PendingPayment,
            OwnerUserId = learner1.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-45)
        };
        var freshPending = new Subscription
        {
            Plan = SubscriptionPlan.StudentPremium,
            Status = SubscriptionStatus.PendingPayment,
            OwnerUserId = learner2.Id,
            CreatedAt = DateTime.UtcNow.AddDays(-2)
        };
        db.Subscriptions.AddRange(oldPending, freshPending);
        await db.SaveChangesAsync(Ct);

        var removed = await subs.CleanupStalePendingAsync(TimeSpan.FromDays(30), Ct);
        Assert.True(removed >= 1);
        Assert.Null(await db.Subscriptions.FindAsync([oldPending.Id], Ct));
        Assert.NotNull(await db.Subscriptions.FindAsync([freshPending.Id], Ct));
    }

    [Fact]
    public async Task Personal_plan_activation_auto_assigns_self_seat_without_key()
    {
        await using var db = fixture.NewContext();
        var learner = PostgresFixture.NewUser("self-seat", UserRole.Student);
        db.AppUsers.Add(learner);
        await db.SaveChangesAsync(Ct);

        var catalog = new PlanCatalogClient(new HttpClient(), new MemoryCache(new MemoryCacheOptions()), NullLogger<PlanCatalogClient>.Instance);
        var subs = new SubscriptionService(db, PostgresFixture.Config(), catalog, new WorkspaceService(db));

        var sub = new Subscription
        {
            Plan = SubscriptionPlan.StudentPremium,
            Period = BillingPeriod.Monthly,
            OwnerUserId = learner.Id,
            Seats = 1
        };
        db.Subscriptions.Add(sub);
        var key = await subs.ActivateAsync(sub);

        Assert.Null(key);
        var seats = await subs.ListSeatsAsync(sub.Id, learner.Id, Ct);
        Assert.NotNull(seats);
        var seat = Assert.Single(seats!);
        Assert.Equal(learner.Id, seat.UserId);
        Assert.Null(seat.RevokedAt);
    }

    [Fact]
    public async Task Password_reset_and_email_verification_tokens_are_single_use_and_persisted_hashed()
    {
        await using var db = fixture.NewContext();
        var user = PostgresFixture.NewUser("recovery-user", UserRole.Student);
        user.MustChangePassword = true;
        db.AppUsers.Add(user);
        await db.SaveChangesAsync(Ct);

        var sent = new List<(string To, string Subject, string Body)>();
        var sender = new CapturingEmailSender(sent);
        var options = Options.Create(new EmailOptions { FromName = "GPOE26", PublicBaseUrl = "https://app.gpoe26.test" });
        var recovery = new AccountRecoveryService(db, sender, options);

        // 1) Réinitialisation de mot de passe
        var resetToken = await recovery.RequestPasswordResetAsync(user.Email!, Ct);
        Assert.NotNull(resetToken);
        Assert.Single(sent);
        Assert.Contains("reinitialiser-mot-de-passe?token=", sent[0].Body);

        // Aucun jeton brut stocké en base
        var storedTokens = await db.AccountTokens.Where(t => t.UserId == user.Id).ToListAsync(Ct);
        Assert.All(storedTokens, t => Assert.NotEqual(resetToken, t.TokenHash));

        Assert.Equal(AccountTokenError.None, await recovery.ResetPasswordAsync(resetToken!, "NouveauMdp2026!", Ct));
        // Rejeu impossible
        Assert.Equal(AccountTokenError.InvalidOrExpired, await recovery.ResetPasswordAsync(resetToken!, "AutreMdp2026!", Ct));

        var reloaded = await db.AppUsers.AsNoTracking().FirstAsync(u => u.Id == user.Id, Ct);
        Assert.False(reloaded.MustChangePassword);
        Assert.True(BCrypt.Net.BCrypt.Verify("NouveauMdp2026!", reloaded.PasswordHash));

        // 2) Vérification d'adresse e-mail
        var (verifErr, verifToken) = await recovery.RequestEmailVerificationAsync(user.Id, Ct);
        Assert.Equal(AccountTokenError.None, verifErr);
        Assert.NotNull(verifToken);
        Assert.Equal(AccountTokenError.None, await recovery.ConfirmEmailVerificationAsync(verifToken!, Ct));
        Assert.Equal(AccountTokenError.InvalidOrExpired, await recovery.ConfirmEmailVerificationAsync(verifToken!, Ct));

        var verified = await db.AppUsers.AsNoTracking().FirstAsync(u => u.Id == user.Id, Ct);
        Assert.True(verified.EmailVerified);
        Assert.NotNull(verified.EmailVerifiedAt);
    }

    [Fact]
    public async Task Universal_account_gains_guardian_hat_from_family_workspace_without_role_change()
    {
        await using var db = fixture.NewContext();
        var user = PostgresFixture.NewUser("universal-hat", UserRole.Student);
        db.AppUsers.Add(user);
        await db.SaveChangesAsync(Ct);

        var workspaces = new WorkspaceService(db);
        await workspaces.EnsureFamilyWorkspaceAsync(user.Id, cancellationToken: Ct);

        var catalog = new PlanCatalogClient(new HttpClient(), new MemoryCache(new MemoryCacheOptions()), NullLogger<PlanCatalogClient>.Instance);
        var subs = new SubscriptionService(db, PostgresFixture.Config(), catalog, workspaces);
        var profiles = new ProfileService(db, subs, new Jwtservice(PostgresFixture.Config()));

        var hats = await profiles.HatsAsync(user);
        Assert.Contains(HatRules.Learner, hats);
        Assert.Contains(HatRules.Guardian, hats);
    }

    private sealed class CapturingEmailSender(List<(string To, string Subject, string Body)> log) : IEmailSender
    {
        public Task SendAsync(string to, string subject, string textBody, CancellationToken ct = default)
        {
            log.Add((to, subject, textBody));
            return Task.CompletedTask;
        }
    }
}
