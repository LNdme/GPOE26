using System.Net;
using System.Text;
using System.Text.Json;
using GPOE26.ActivityEvents;
using GPOE26.Models;
using GPOE26.Models.Contracts;
using GPOE26.Models.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace GPOE26.Tests;

public sealed class ModelsGatewayTests
{
    private sealed class TestModelsDbContext(DbContextOptions<TestModelsDbContext> options)
        : DbContext(options), IModelsDbContext, IActivityOutboxDbContext
    {
        public DbSet<ModelProviderRecord> ModelProviders => Set<ModelProviderRecord>();
        public DbSet<ModelDefinitionRecord> ModelDefinitions => Set<ModelDefinitionRecord>();
        public DbSet<UserProviderCredential> UserProviderCredentials => Set<UserProviderCredential>();
        public DbSet<WorkspaceModelPolicy> WorkspaceModelPolicies => Set<WorkspaceModelPolicy>();
        public DbSet<ModelRequestRecord> ModelRequests => Set<ModelRequestRecord>();
        public DbSet<ModelUsageRecord> ModelUsageRecords => Set<ModelUsageRecord>();
        public DbSet<ProviderPricingRecord> ProviderPricings => Set<ProviderPricingRecord>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<ProcessedActivityEvent> ProcessedActivityEvents => Set<ProcessedActivityEvent>();
        public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureActivityOutbox();
            modelBuilder.ConfigureModelsGateway();
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(responder(request));
        }
    }

    private static (TestModelsDbContext Db, ModelGatewayService<TestModelsDbContext> Gateway, EfCredentialStore<TestModelsDbContext> Credentials, AesGcmEnvelopeEncryptor Encryptor)
        CreateHarness(
            Func<HttpRequestMessage, HttpResponseMessage> openAiResponder,
            Func<HttpRequestMessage, HttpResponseMessage>? anthropicResponder = null,
            ModelsGatewayOptions? gwOpts = null)
    {
        var dbOpts = new DbContextOptionsBuilder<TestModelsDbContext>()
            .UseInMemoryDatabase($"models-gw-{Guid.NewGuid():N}")
            .Options;
        var db = new TestModelsDbContext(dbOpts);

        var encOpts = Options.Create(new ModelsEncryptionOptions
        {
            ActiveKeyVersion = "v1",
            MasterKeys = new Dictionary<string, string>
            {
                ["v1"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789ABCDEF0123456789ABCDEF")),
                ["v2"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("FEDCBA9876543210FEDCBA9876543210"))
            }
        });
        var encryptor = new AesGcmEnvelopeEncryptor(encOpts);
        var outbox = new EfOutboxWriter<TestModelsDbContext>(
            db, Options.Create(new OutboxOptions { Enabled = true, ProducerName = "models-gateway" }), TimeProvider.System);
        var credentials = new EfCredentialStore<TestModelsDbContext>(db, encryptor, outbox, TimeProvider.System);
        var pricing = new EfPricingCatalog<TestModelsDbContext>(db);
        var gatewayOpts = Options.Create(gwOpts ?? new ModelsGatewayOptions
        {
            DefaultProviderCode = "openrouter",
            DefaultModelCode = "gpt-4o-mini",
            DefaultOpenAiBaseUrl = "https://openrouter.example/api/v1",
            AnthropicBaseUrl = "https://anthropic.example",
            PlatformOpenAiApiKey = "platform-openai-test-key",
            PlatformAnthropicApiKey = "platform-anthropic-test-key",
            DefaultDailyPlatformRequestLimit = 10,
            DefaultMonthlyPlatformBudgetUsd = 5.00m
        });
        var policyResolver = new EfPolicyAndQuotaResolver<TestModelsDbContext>(db, gatewayOpts, TimeProvider.System);

        var openAiAdapter = new OpenAiCompatibleProviderAdapter(new HttpClient(new StubHttpMessageHandler(openAiResponder)));
        var anthropicAdapter = new AnthropicProviderAdapter(new HttpClient(new StubHttpMessageHandler(
            anthropicResponder ?? (_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"content":[{"type":"text","text":"Réponse Claude"}],"usage":{"input_tokens":500,"output_tokens":200,"cache_read_input_tokens":100}}""")
            }))));

        var gateway = new ModelGatewayService<TestModelsDbContext>(
            db,
            [openAiAdapter, anthropicAdapter],
            credentials,
            pricing,
            policyResolver,
            outbox,
            gatewayOpts,
            TimeProvider.System);

        return (db, gateway, credentials, encryptor);
    }

    [Fact]
    public void EnvelopeEncryptionRoundTripAndMasterKeyRotationPreservePlaintext()
    {
        var encOpts = Options.Create(new ModelsEncryptionOptions
        {
            ActiveKeyVersion = "v1",
            MasterKeys = new Dictionary<string, string>
            {
                ["v1"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("0123456789ABCDEF0123456789ABCDEF")),
                ["v2"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("FEDCBA9876543210FEDCBA9876543210"))
            }
        });
        var encryptor = new AesGcmEnvelopeEncryptor(encOpts);
        const string secret = "byok-super-secret-token-9876";

        var (envelopeV1, versionV1) = encryptor.Encrypt(secret);
        Assert.Equal("v1", versionV1);
        Assert.DoesNotContain(secret, envelopeV1, StringComparison.Ordinal);
        Assert.Equal(secret, encryptor.Decrypt(envelopeV1));

        var (envelopeV2, versionV2) = encryptor.RewrapDek(envelopeV1, "v2");
        Assert.Equal("v2", versionV2);
        Assert.DoesNotContain(secret, envelopeV2, StringComparison.Ordinal);
        Assert.Equal(secret, encryptor.Decrypt(envelopeV2));
    }

    [Fact]
    public async Task ByokSecretNeverLeaksInMaskedDtoErrorsDatabaseOrOutbox()
    {
        var ct = TestContext.Current.CancellationToken;
        const string rawByokKey = "byok-top-secret-leak-probe-4321";

        // Le fournisseur upstream renvoie volontairement la clé dans son message d'erreur HTTP 500
        var (db, gateway, credentials, _) = CreateHarness(
            openAiResponder: _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent($"Upstream error echoing key={rawByokKey}")
            });
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        var stored = await credentials.StoreUserKeyAsync(userId, "openrouter", rawByokKey, "Ma clé", ct);

        Assert.Equal("4321", stored.KeyLast4);
        Assert.DoesNotContain(rawByokKey, JsonSerializer.Serialize(stored), StringComparison.Ordinal);

        var ex = await Assert.ThrowsAsync<ModelGatewayException>(() =>
            gateway.CompleteAsync(new ModelChatRequest(
                UserId: userId,
                WorkspaceId: null,
                Messages: [new("user", "Bonjour")],
                PreferredProvider: "openrouter",
                PreferredModel: "gpt-4o-mini",
                RequestedFunding: FundingSource.UserFunded), ct));

        // La clé ne doit apparaître ni dans l'exception, ni en base, ni dans l'Outbox
        Assert.DoesNotContain(rawByokKey, ex.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", ex.Message, StringComparison.Ordinal);

        var allDbCredentials = await db.UserProviderCredentials.ToListAsync(ct);
        Assert.All(allDbCredentials, c => Assert.DoesNotContain(rawByokKey, c.EncryptedEnvelope, StringComparison.Ordinal));

        var allOutbox = await db.OutboxMessages.ToListAsync(ct);
        Assert.All(allOutbox, m => Assert.DoesNotContain(rawByokKey, m.PayloadJson, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingOrRevokedByokNeverFallsBackSilentlyToPlatformBudget()
    {
        var ct = TestContext.Current.CancellationToken;
        var upstreamCalled = false;
        var (db, gateway, credentials, _) = CreateHarness(
            openAiResponder: _ =>
            {
                upstreamCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}]}""")
                };
            });
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        var key = await credentials.StoreUserKeyAsync(userId, "openrouter", "byok-revoked-key-1111", null, ct);
        await credentials.RevokeUserKeyAsync(userId, key.Id, ct);

        var ex = await Assert.ThrowsAsync<ModelGatewayException>(() =>
            gateway.CompleteAsync(new ModelChatRequest(
                UserId: userId,
                WorkspaceId: null,
                Messages: [new("user", "Test")],
                PreferredProvider: "openrouter",
                RequestedFunding: FundingSource.UserFunded), ct));

        Assert.Equal("byok_credential_invalid", ex.Code);
        Assert.False(upstreamCalled);
    }

    [Fact]
    public async Task PlatformAndByokCallsRecordVersionedPricingAndPreserveNullTokensWhenUnavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, gateway, credentials, _) = CreateHarness(
            openAiResponder: _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                // Pas de champ usage : tokens doivent rester null (jamais inventés)
                Content = new StringContent("""{"choices":[{"message":{"content":"Réponse OpenAI sans usage"}}]}""")
            });
        await using var _ = db;

        db.ProviderPricings.Add(new ProviderPricingRecord
        {
            ProviderCode = "anthropic",
            ModelCode = "claude-sonnet-4",
            EffectiveFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            InputPerMillion = 3.00m,
            OutputPerMillion = 15.00m,
            CachedInputPerMillion = 0.30m,
            Currency = "USD",
            Version = "2026-12-v1"
        });
        await db.SaveChangesAsync(ct);

        var userId = Guid.CreateVersion7();
        await credentials.StoreUserKeyAsync(userId, "anthropic", "byok-anthropic-key-9999", "Claude perso", ct);

        // 1) Appel PlatformFunded sur OpenAI-compatible sans usage -> tokens null + Unavailable
        var platformResp = await gateway.CompleteAsync(new ModelChatRequest(
            UserId: userId,
            WorkspaceId: null,
            Messages: [new("user", "Explique la gravitation")],
            PreferredProvider: "openrouter",
            PreferredModel: "gpt-4o-mini",
            RequestedFunding: FundingSource.PlatformFunded), ct);

        Assert.Equal(FundingSource.PlatformFunded, platformResp.FundingSource);
        Assert.Null(platformResp.Usage.InputTokens);
        Assert.Null(platformResp.Usage.OutputTokens);
        Assert.Equal(MeasurementSource.Unavailable, platformResp.Usage.Source);
        Assert.Null(platformResp.EstimatedCost);

        // 2) Appel UserFunded (BYOK) sur Anthropic avec usage réel -> coût calculé depuis tarif versionné
        var byokResp = await gateway.CompleteAsync(new ModelChatRequest(
            UserId: userId,
            WorkspaceId: null,
            Messages: [new("system", "Tu es un assistant."), new("user", "Bonjour Claude")],
            PreferredProvider: "anthropic",
            PreferredModel: "claude-sonnet-4",
            RequestedFunding: FundingSource.UserFunded), ct);

        Assert.Equal(FundingSource.UserFunded, byokResp.FundingSource);
        Assert.Equal(500, byokResp.Usage.InputTokens);
        Assert.Equal(200, byokResp.Usage.OutputTokens);
        Assert.Equal(100, byokResp.Usage.CachedInputTokens);
        Assert.Equal(MeasurementSource.ProviderResponse, byokResp.Usage.Source);
        Assert.Equal("2026-12-v1", byokResp.PricingVersion);
        // 400 uncached input * 3/1M = 0.0012 ; 100 cached * 0.3/1M = 0.00003 ; 200 output * 15/1M = 0.003 => 0.00423
        Assert.Equal(0.00423m, byokResp.EstimatedCost);

        // Vérifie la séparation stricte dans le résumé d'usage et l'absence de prompt dans l'Outbox
        var breakdown = await gateway.GetUserUsageAsync(userId, DateTimeOffset.UtcNow.AddDays(-1), ct);
        Assert.Equal(2, breakdown.Count);
        Assert.Contains(breakdown, b => b.FundingSource == FundingSource.PlatformFunded && b.ProviderCode == "openrouter");
        Assert.Contains(breakdown, b => b.FundingSource == FundingSource.UserFunded && b.ProviderCode == "anthropic");

        var outboxEvents = await db.OutboxMessages.ToListAsync(ct);
        Assert.Contains(outboxEvents, e => e.EventType == ActivityEventTypes.ModelUsageRecordedV1);
        Assert.All(outboxEvents, e => Assert.DoesNotContain("Explique la gravitation", e.PayloadJson, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PlatformQuotaTriggers80PercentWarningAndBlocksAt100PercentWithHttp429()
    {
        var ct = TestContext.Current.CancellationToken;
        var (db, gateway, _, _) = CreateHarness(
            openAiResponder: _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"ok"}}],"usage":{"prompt_tokens":10,"completion_tokens":5}}""")
            },
            gwOpts: new ModelsGatewayOptions
            {
                DefaultProviderCode = "openrouter",
                DefaultModelCode = "gpt-4o-mini",
                DefaultOpenAiBaseUrl = "https://openrouter.example/api/v1",
                PlatformOpenAiApiKey = "platform-key",
                DefaultDailyPlatformRequestLimit = 5,
                DefaultMonthlyPlatformBudgetUsd = 100m
            });
        await using var _ = db;

        var userId = Guid.CreateVersion7();
        ModelChatResponse? last = null;
        for (var i = 0; i < 5; i++)
        {
            last = await gateway.CompleteAsync(new ModelChatRequest(
                UserId: userId,
                WorkspaceId: null,
                Messages: [new("user", "ping")],
                RequestedFunding: FundingSource.PlatformFunded), ct);
        }

        // À la 5e requête (4/5 déjà utilisées = 80 %), avertissement 80 % déclenché
        Assert.NotNull(last);
        Assert.True(last.QuotaWarning80Percent);

        // À la 6e requête (5/5 = 100 %), blocage HTTP 429
        var ex = await Assert.ThrowsAsync<ModelGatewayException>(() =>
            gateway.CompleteAsync(new ModelChatRequest(
                UserId: userId,
                WorkspaceId: null,
                Messages: [new("user", "ping")],
                RequestedFunding: FundingSource.PlatformFunded), ct));
        Assert.Equal("quota_exceeded", ex.Code);
        Assert.Equal(429, ex.StatusCode);
    }
}
