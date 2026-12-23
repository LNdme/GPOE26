using System.Security.Claims;
using System.Text;
using GPOE26.ApiService.Explorer;
using GPOE26.ServiceDefaults.Branding;
using GPOE26.ServiceDefaults.RateLimits;
using GPOE26.ServiceDefaults.Storage;
using GPOE26.Workspaces.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using User.Model;
using User.Service;

namespace GPOE26.Logic.Tests;

public class BackendP1Tests
{
    // ─── P3c : Casquettes serveur sans catégorisation utilisateur ──────────────

    [Fact]
    public void Every_authenticated_user_has_learner_hat_regardless_of_legacy_role()
    {
        foreach (var legacyRole in new[] { "Student", "Teacher", "Parent", "" })
        {
            var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()) };
            if (legacyRole.Length > 0) claims.Add(new Claim("role", legacyRole));
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "jwt"));

            Assert.True(principal.HasHat(WorkspaceHats.Learner));
        }

        var anonymous = new ClaimsPrincipal(new ClaimsIdentity());
        Assert.False(anonymous.HasHat(WorkspaceHats.Learner));
    }

    [Fact]
    public void Workspace_roles_grant_contextual_hats_without_global_role_categorization()
    {
        // Utilisateur universel inscrit sans catégorie (role=Student en base), mais gardien d'un espace Famille
        var familyWorkspaceId = Guid.NewGuid();
        var familyPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("role", "Student"),
            new Claim("hats", WorkspaceHats.Learner),
            new Claim(WorkspaceClaimTypes.Id, familyWorkspaceId.ToString()),
            new Claim(WorkspaceClaimTypes.Kind, WorkspaceKinds.Family),
            new Claim(WorkspaceClaimTypes.Role, WorkspaceRoles.Guardian),
            new Claim(WorkspaceClaimTypes.Role, WorkspaceRoles.Owner),
        ], "jwt"));

        Assert.True(familyPrincipal.HasHat(WorkspaceHats.Learner));
        Assert.True(familyPrincipal.HasHat(WorkspaceHats.Guardian));
        Assert.True(familyPrincipal.HasHat(WorkspaceHats.Manager));
        Assert.False(familyPrincipal.HasHat(WorkspaceHats.Teacher));

        var wsContext = familyPrincipal.GetWorkspaceContext();
        Assert.True(SubscriptionService.CanPurchase(SubscriptionPlan.Family, familyPrincipal.EffectiveHats(), wsContext));
        Assert.True(SubscriptionService.CanPurchase(SubscriptionPlan.StudentPremium, familyPrincipal.EffectiveHats(), wsContext));
    }

    [Fact]
    public void Legacy_token_without_hats_claim_falls_back_to_role_claim()
    {
        var legacyTeacher = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("role", "Teacher")
        ], "jwt"));

        Assert.True(legacyTeacher.HasHat(WorkspaceHats.Learner));
        Assert.True(legacyTeacher.HasHat(WorkspaceHats.Teacher));
        Assert.False(legacyTeacher.HasHat(WorkspaceHats.Guardian));
    }

    [Fact]
    public void Subscription_feature_and_redeem_rules_use_hats_not_fixed_categories()
    {
        IReadOnlyCollection<string> learnerOnly = [HatRules.Learner];
        IReadOnlyCollection<string> managerHats = [HatRules.Learner, HatRules.Manager];
        IReadOnlyCollection<string> payerHats = [HatRules.Learner, HatRules.Payer];

        Assert.True(SubscriptionService.FeatureAllowedFor("tutor-ai", learnerOnly));
        Assert.False(SubscriptionService.FeatureAllowedFor("teacher-agent", learnerOnly));
        Assert.True(SubscriptionService.FeatureAllowedFor("teacher-agent", managerHats));
        Assert.True(SubscriptionService.FeatureAllowedFor("family-view", payerHats));

        Assert.True(SubscriptionService.CanRedeem(SubscriptionPlan.StudentPremium, learnerOnly));
        Assert.True(SubscriptionService.CanRedeem(SubscriptionPlan.Family, learnerOnly));
        Assert.False(SubscriptionService.CanRedeem(SubscriptionPlan.Teacher, learnerOnly));
        Assert.True(SubscriptionService.CanRedeem(SubscriptionPlan.Teacher, managerHats));
    }

    // ─── B12 : Jetons de récupération et limitation de débit ───────────────────

    [Fact]
    public void Account_recovery_tokens_are_high_entropy_and_sha256_hashed()
    {
        var t1 = AccountRecoveryService.GenerateRawToken();
        var t2 = AccountRecoveryService.GenerateRawToken();
        Assert.NotEqual(t1, t2);
        Assert.True(t1.Length >= 40);
        Assert.DoesNotContain('+', t1);
        Assert.DoesNotContain('/', t1);
        Assert.DoesNotContain('=', t1);

        var h1 = AccountRecoveryService.HashToken(t1);
        Assert.Equal(64, h1.Length);
        Assert.NotEqual(t1, h1);
        Assert.Equal(h1, AccountRecoveryService.HashToken(" " + t1 + " "));
    }

    [Fact]
    public void Account_recovery_rate_rule_covers_reset_and_verification_endpoints()
    {
        var req1 = new DefaultHttpContext().Request;
        req1.Method = "POST";
        req1.Path = "/auth/forgot-password";
        Assert.True(RateRules.AccountRecovery.Matches(req1));

        var req2 = new DefaultHttpContext().Request;
        req2.Method = "POST";
        req2.Path = "/auth/reset-password";
        Assert.True(RateRules.AccountRecovery.Matches(req2));

        var req3 = new DefaultHttpContext().Request;
        req3.Method = "POST";
        req3.Path = "/auth/verify-email/confirm";
        Assert.True(RateRules.AccountRecovery.Matches(req3));
    }

    // ─── C13 : Stockage objet (Local + S3 SigV4) ───────────────────────────────

    [Fact]
    public async Task Local_object_storage_saves_reads_deletes_and_blocks_traversal()
    {
        var root = Path.Combine(Path.GetTempPath(), $"gpoe26-store-{Guid.NewGuid():N}");
        try
        {
            var storage = new LocalDiskObjectStorage(root);
            var payload = Encoding.UTF8.GetBytes("%PDF-1.4 sample content");
            await storage.PutAsync("uploads/cours/test.pdf", new MemoryStream(payload), "application/pdf");

            Assert.True(await storage.ExistsAsync("uploads/cours/test.pdf"));
            await using (var read = await storage.OpenReadAsync("uploads/cours/test.pdf"))
            {
                Assert.NotNull(read);
                using var ms = new MemoryStream();
                await read!.CopyToAsync(ms);
                Assert.Equal(payload, ms.ToArray());
            }

            await storage.DeleteAsync("uploads/cours/test.pdf");
            Assert.False(await storage.ExistsAsync("uploads/cours/test.pdf"));

            await Assert.ThrowsAsync<ArgumentException>(() =>
                storage.PutAsync("../escape.pdf", new MemoryStream(payload), "application/pdf"));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                storage.OpenReadAsync("uploads/../../etc/passwd"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void S3_sigv4_signer_produces_valid_authorization_and_amz_headers()
    {
        var req = new HttpRequestMessage(HttpMethod.Put, "https://storage.example.test/my-bucket/uploads/cours/a.pdf");
        var utc = new DateTime(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc);
        const string hash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        S3CompatibleObjectStorage.SignRequest(req, "/my-bucket/uploads/cours/a.pdf", hash, "eu-west-1", "AKIAEXAMPLE", "SECRETKEY", utc);

        var auth = Assert.Single(req.Headers.GetValues("Authorization"));
        Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAEXAMPLE/20261223/eu-west-1/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=", auth);
        Assert.Equal("20261223T180000Z", Assert.Single(req.Headers.GetValues("x-amz-date")));
        Assert.Equal(hash, Assert.Single(req.Headers.GetValues("x-amz-content-sha256")));
    }

    // ─── Explorer arXiv : Classeur local intégré + HybridArxivRanker ──────────

    [Fact]
    public async Task Local_arxiv_ranker_ranks_by_profile_and_freshness_without_using_history_unless_opted_in()
    {
        var now = new DateTimeOffset(2026, 12, 23, 18, 0, 0, TimeSpan.Zero);
        var papers = new List<ArxivPaper>
        {
            new("2612.00001", "Cooking Recipes with Graphs", ["A. Author"], "Unrelated abstract.", now.AddDays(-2), "https://arxiv.org/abs/2612.00001"),
            new("2612.00002", "Quantum Physics Foundations for Attention Models", ["B. Author"], "Explores quantum mechanics and attention.", now.AddDays(-1), "https://arxiv.org/abs/2612.00002"),
            new("2612.00003", "Older Attention Study", ["C. Author"], "Attention layers in neural nets.", now.AddDays(-120), "https://arxiv.org/abs/2612.00003"),
        };

        var ranker = new LocalArxivRanker(new FixedTime(now));
        var withoutHistory = await ranker.RankAsync(new ArxivRankRequest(
            Query: "attention",
            Level: "Higher",
            Goal: "Curiosity",
            Subjects: ["physics"],
            UseHistory: false,
            History: ["private tutor chat should never be used"],
            Papers: papers,
            LevelBand: "Higher",
            DocumentTypes: ["article"],
            Interests: ["quantum physics"],
            Interactions: [new ArxivRecommendationInteraction("Arxiv", "2612.00002", "Feedback", "LessLikeThis")]),
            CancellationToken.None);

        Assert.Null(withoutHistory.Error);
        Assert.NotNull(withoutHistory.Papers);
        Assert.Equal("2612.00002", withoutHistory.Papers![0].Id);
        Assert.Contains("quantum physics", withoutHistory.Papers[0].Reason, StringComparison.OrdinalIgnoreCase);

        // Avec opt-in explicite : le retour LessLikeThis déclasse 2612.00002
        var withHistory = await ranker.RankAsync(new ArxivRankRequest(
            Query: "attention",
            Level: "Higher",
            Goal: "Curiosity",
            Subjects: ["physics"],
            UseHistory: true,
            History: [],
            Papers: papers,
            LevelBand: "Higher",
            DocumentTypes: ["article"],
            Interests: ["quantum physics"],
            Interactions: [new ArxivRecommendationInteraction("Arxiv", "2612.00002", "Feedback", "LessLikeThis")]),
            CancellationToken.None);

        Assert.Null(withHistory.Error);
        Assert.NotEqual("2612.00002", withHistory.Papers![0].Id);
    }

    [Fact]
    public async Task Hybrid_arxiv_ranker_uses_local_ranker_by_default_when_no_external_endpoint_is_configured()
    {
        var options = Options.Create(new ArxivExplorerOptions());
        var hosted = new HostedArxivRanker(new HttpClient(), options);
        var local = new LocalArxivRanker();
        var hybrid = new HybridArxivRanker(hosted, local, options);

        var result = await hybrid.RankAsync(new ArxivRankRequest(
            "transformer", null, null, [], false, [],
            [new ArxivPaper("2612.99999", "Transformer Scaling Laws", ["Ada"], "Scaling laws.", DateTimeOffset.UtcNow, "https://arxiv.org/abs/2612.99999")]),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.Single(result.Papers!);
        Assert.Equal("2612.99999", result.Papers![0].Id);
    }

    [Fact]
    public void Arxiv_thumbnail_resolver_extracts_first_scientific_figure_and_skips_logos()
    {
        const string html = """
            <html><body>
            <img src="https://static.arxiv.org/static/design-system/latest/logos/arxiv-logo.svg" />
            <img src="data:image/png;base64,AAAA" />
            <img src="2612.37754v1/img_overview.png" alt="Figure 1" />
            <img src="2612.37754v1/img_second.png" alt="Figure 2" />
            </body></html>
            """;

        var url = ArxivThumbnailResolver.ExtractFirstFigureUrl(html, new Uri("https://arxiv.org/html/2612.37754v1"));
        Assert.Equal("https://arxiv.org/html/2612.37754v1/img_overview.png", url);
    }

    // ─── Marque plateforme configurable ────────────────────────────────────────

    [Fact]
    public void Platform_branding_defaults_to_gpoe26_without_hardcoded_school_name()
    {
        var defaults = new PlatformBrandingOptions();
        Assert.Equal("GPOE26", defaults.Name);
        Assert.DoesNotContain("Lycée", defaults.Name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Lycée", defaults.Tagline, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FixedTime(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
