# Conventions d'ingénierie — Backend V2

**Statut :** Actif (Phase 1)
**Applicabilité :** Tous les nouveaux modules V2 (`GPOE26.Activity`, `GPOE26.Identity`, `GPOE26.Models`, `GPOE26.Agent.*`) et toute route/fonctionnalité ajoutée ou migrée dans les hôtes existants.

---

## 1. Routes, versionnement et contrats HTTP

- **Routes V2** : préfixe obligatoire `/api/v1/...`. Les routes existantes (`/auth/*`, `/cours/*`, `/tutor/*`, `/quiz/*`, `/api/*`) restent inchangées pendant la coexistence.
- **Erreurs standard (RFC 9457)** : utiliser `ProblemDetails` (`type`, `title`, `status`, `detail`, `extensions.code` stable en `snake_case`, `extensions.traceId`). Jamais de stack trace ni de secret en réponse.
- **Pagination** : curseur opaque (`cursor`, `limit` borné, défaut 20, max 100) pour toute liste V2.
- **Idempotence** : en-tête `Idempotency-Key` obligatoire sur les opérations coûteuses (création de run d'agent, ajout de credential BYOK, débit de quota).
- **Streaming** : SSE (`text/event-stream`) avec `Last-Event-ID`, cœur/keep-alive périodique, propagation de `CancellationToken`, et endpoint de polling de secours.
- **Validation** : règles métier dans le domaine + DataAnnotations (`AddValidation()`), jamais uniquement côté client.

## 2. Identifiants, temps et données

- **Identifiants** : `Guid.CreateVersion7()` (.NET 10 natif) pour toute nouvelle entité V2.
- **Dates** : exclusivement UTC (`DateTimeOffset.UtcNow` / `DateTime.UtcNow`, colonne PostgreSQL `timestamptz`).
- **Énumérations** : stockées en chaîne lisible (`HasConversion<string>()`), jamais en entier ordinal.
- **Schémas PostgreSQL** : chaque nouveau module possède son schéma ou préfixe propre (`activity_*`, `identity_*`, `models_*`, `agents_*`). Aucun `JOIN` inter-modules.
- **Migrations** : stratégie **expand/contract** ; `EnsureCreated` / `EnsureCreatedAsync` strictement interdit en code de production (vérifié par `GPOE26.Architecture.Tests`).

## 3. Configuration, secrets et feature flags

- **Options fortement typées** : toutes les nouvelles configurations utilisent `AddOptions<TOptions>().BindConfiguration(Section).ValidateDataAnnotations().ValidateOnStart()`.
- **Feature flags V2** : section `FeatureFlags` dans `IConfiguration` via `V2FeatureFlags` (`GPOE26.ServiceDefaults/Features/V2FeatureFlags.cs`). Tout flux migré est protégé par un drapeau désactivable instantanément (rollback immédiat).
- **Secrets** : jamais versionnés dans Git, jamais écrits dans les logs, traces ou événements Outbox. Utiliser `Redaction` / masquage (`…last4`) pour toute clé affichée.

## 4. Observabilité et événements

- **Corrélation** : chaque requête propage `Activity.Current?.TraceId` et l'en-tête `X-Correlation-Id` (généré si absent) vers les logs et les événements Outbox.
- **Événements métier** : émis via `IOutboxWriter` (`GPOE26.Activity`) dans la **même transaction** que la mutation métier, avec un nom versionné (`<domaine>.<entité>.<action>.v1`).
- **Zéro contenu sensible dans les événements** : jamais de mot de passe, jeton, clé API, contenu de prompt ou réponse LLM dans `PayloadJson`.

## 5. Qualité, tests et CI

- **Tests d'architecture** : `GPOE26.Architecture.Tests` doit rester 100 % vert à chaque PR.
- **Couverture ciblée** : ≥ 80 % sur les règles de domaine V2, 100 % sur les invariants de sécurité critique (non-fuite de secrets, isolation multi-tenant, idempotence Outbox).
- **Hygiène xUnit v3** : passer `TestContext.Current.CancellationToken` dans les nouveaux tests asynchrones (évite les warnings `xUnit1051`).
- **CI bloquante** : build + tests (`--filter "Category!=Integration"`) + `GPOE26.Architecture.Tests` + audit NuGet vulnérable (`--vulnerable --include-transitive`).
