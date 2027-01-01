# Phase 0 — Audit de l'état actuel (`v2-baseline`)

**Date de l'audit :** 31 décembre 2026
**Commit de référence :** `d65f2ff` (`master`, tag `v2-baseline`)
**Branche de travail :** `feat/backend-v2-phase0`
**SDK vérifié :** `.NET 10.0.115` (`global.json` configure `Microsoft.Testing.Platform`)

---

## 1. Résultats des commandes de baseline

| Vérification | Commande | Résultat |
|---|---|---|
| Build solution | `dotnet build GPOE26.slnx --no-restore` | **Succès — 0 erreur**, 77 warnings (`xUnit1051` dans `GPOE26.Logic.Tests` et `GPOE26.Tests`) |
| Tests unitaires / logique | `dotnet test --solution GPOE26.slnx --no-build --no-restore --filter "Category!=Integration"` | **980 réussis, 0 échec, 1 ignoré** (`UserWorkspaceSchemaTests` nécessite `GPOE26_USER_TEST_CONNECTION_STRING`) |
| Audit NuGet | `dotnet list GPOE26.slnx package --vulnerable --include-transitive` | **0 paquet vulnérable** sur l'ensemble des 18 projets |
| Scan rapide de secrets | Recherche motifs clés API (`sk-`, `ghp_`, `AIza`, `AKIA`) | **0 fuite détectée** (seule une clé JWT de développement documentée existe dans `AppHost.cs`, rejetée hors `Development` par `JwtSigningKey.Require`) |
| PR ouvertes | `gh pr list --state open` | **1 PR ouverte** : #25 (`feat/phase4c-deliverable-simulations` — Phase 4C Simulations interactives & KaTeX) |

### Détail par projet de tests
- `Quiz.Tests` : 47 réussis (2.3 s)
- `GPOE26.Tests` : 89 réussis, 1 ignoré (6.7 s)
- `GPOE26.Logic.Tests` : 778 réussis (13.6 s)
- `User.Tests` : 66 réussis / tests Postgres via `PostgresFixture` (32.7 s) — total rapporté MTP : 981 (980 passed, 1 skipped).

---

## 2. Inventaire des services, données et endpoints

Inventaires bruts archivés dans :
- `docs/backend-v2/inventories/endpoints.txt` (**268 routes Minimal API** recensées)
- `docs/backend-v2/inventories/entities.txt` (**57 `DbSet<T>`** + mappings `ToTable`)
- `docs/backend-v2/inventories/auth.txt` (**98 points** d'authentification / autorisation / workspace)

| Service / Hôte | DbContext | Base Aspire | Mécanisme de schéma actuel | Rôle principal |
|---|---|---|---|---|
| `User` | `UserContext` (23 `DbSet`) | `userdb` | `UserSchema.EnsureAsync` + `UserDataMigrations` (SQL idempotent, table `SchemaVersions`) | Comptes (`AppUser`), JWT, `AccountRecovery` (forgot/reset/verify email), `Workspaces`, classes, parents, abonnements, grants MCP |
| `GPOE26.ApiService` | `ApiServiceContext` | `LyceeDB` | `SiteSchema.EnsureAsync` (SQL idempotent ; migrations EF mars 2026 obsolètes au boot) | Site/actualités, plans d'abonnement, Explorer arXiv & profils chercheurs, Study Studio (`UserStudyStudio`, `StudyDocument`) |
| `Chat` | `TutorContext` | `chatdb` | Schéma au démarrage | Tuteur IA, agents enseignant/site/projet/article, mémoire d'agents, quotas IA, exécution MAF, MCP et `DockerPythonSandbox` |
| `Cours` | `CoursContext` | `coursdb` | Schéma au démarrage (migrations EF mars 2026) | Bibliothèque de cours, import PDF/DOCX/web, structuration PDF en arrière-plan (`PdfStructuringWorker`), contenus vivants |
| `Quiz` | `EvaluationContext` | `quizdb` | `EvaluationSchema.EnsureAsync` | Évaluations, génération quiz IA, correction IA, transcription copies, progression |
| `GPOE26.Web` | — | — | — | Front Blazor Interactive Server (`ProtectedLocalStorage` via `BrowserSessionStore`), clients HTTP résilients vers les 5 services |
| `GPOE26.Windows` | SQLite local | — | — | Application WinUI 3 hors ligne/synchronisée (hors `GPOE26.slnx`, validée en CI sur `windows-latest`) |

### Écart d'environnement PostgreSQL constaté
- **Aspire local (`GPOE26.AppHost/AppHost.cs`)** : `pgvector/pgvector:pg18` (PostgreSQL 18).
- **CI GitHub (`.github/workflows/ci.yml`)** : `postgres:16`.
- **Action** : garder des DDL/migrations compatibles PG 16+ et aligner la version cible en ADR-0003 / CI.

---

## 3. Audit des briques transverses déjà présentes

### 3.1 Identité & Workspaces (`User`, `GPOE26.Workspaces.Abstractions`)
- `AppUser.Id` est un `Guid` référencé par tous les domaines (`Workspaces`, `Chat`, `Cours`, `Quiz`, `ApiService` Studio).
- Authentification actuelle : `/auth/register`, `/auth/login`, `/auth/refresh` (re-émission JWT bornée à `Jwt:MaxSessionHours = 12h`), `/auth/me`.
- **Récupération de compte déjà présente** : `/auth/forgot-password`, `/auth/reset-password`, `/auth/verify-email/request`, `/auth/verify-email/confirm` via `AccountRecoveryService` et `AccountTokens` (hash SHA-256, expiration, usage unique) + `SmtpOrLoggingEmailSender`.
- **Manquant pour la V2** : OAuth Google/GitHub, `ExternalIdentities`, `UserSessions` révocables côté serveur, `RefreshTokens` opaques tournants, liaison/dissociation de fournisseurs, `IdentityAuditLog`, BFF cookie `HttpOnly` dans `GPOE26.Web`, PKCE desktop pour `GPOE26.Windows`.
- **Rôles scolaires vs généraux** : `UserRole` (`Student`/`Teacher`/`Parent`) et `HatRules` sont encore embarqués dans le JWT ; `WorkspaceTokenContext` (`Personal`/`Family`/`Organization`) est déjà en place et validé inter-services.

### 3.2 Modèles LLM (`GPOE26.ServiceDefaults.Llm`)
- `LlmClient` est le client unique partagé par `Chat`, `Cours`, `Quiz` et `GPOE26.ApiService`.
- Capacités déjà présentes : OpenAI-compatible (OpenRouter par défaut, ou Ollama/local), repli sur liste de modèles (`Models` / `VisionModels`), streaming SSE (`ReadStreamLine`, `ThinkingFilter`), parsing `LlmUsage` (`prompt_tokens`, `completion_tokens`, `reasoning_tokens`, `cached_tokens`), `AiQuotaRules`.
- **Manquant pour la V2** : passerelle centralisée (`GPOE26.Models`), BYOK chiffré par utilisateur, séparation `PlatformFunded` vs `UserFunded`, catalogue tarifaire versionné (`ProviderPricing`), persistance `ModelRequests`/`ModelUsage`, adaptateur Anthropic, politiques de routage/fallback.

### 3.3 Agents, Sandboxes & Évals (`GPOE26.Agent.*`, `GPOE26.Evals`)
- `GPOE26.Agent.Abstractions` : contrats stables (`IAgentRuntime`, `AgentRunRequest`, `AgentRunEvent`, `AgentProfileCatalog`, `AgentExtensionManifest`, `McpReadOnlyPolicy`, `IAgentToolExecutor`).
- `GPOE26.Agent.Runtime.Maf` : basé sur `Microsoft.Agents.AI.OpenAI 1.28.0`, streaming réel opérationnel.
- `GPOE26.Agent.Runtime.Mcp` : basé sur `ModelContextProtocol 1.4.1`, sandbox Docker + réseau interne + proxy egress (`tools/mcp-egress`).
- `Chat/Service/PythonCodeSandbox.cs` : sandbox Docker Python déjà présente.
- `COMPARAISON_HARNESS_PI.md` : évaluation initiale déjà réalisée sur `earendil-works/pi` (licence MIT, protocole RPC/SDK Node, nécessite isolation externe).
- `GPOE26.Evals` + `evals/` : socle d'évaluations existant (`EvalCase`, `Judge`, `Rules`, `Results`), prêt à être branché sur les bascules Phase 3+.
- **Manquant pour la V2** : persistance des runs (`AgentRuns`, `AgentRunEvents`), file de travaux PostgreSQL (`SKIP LOCKED`), worker autonome (`GPOE26.Agent.Worker`), leases/heartbeats, approbations humaines persistantes avec expiration, streaming SSE reprenable (`Last-Event-ID`).

### 3.4 Stockage objet, Rate Limiting & Observabilité (`GPOE26.ServiceDefaults`)
- `IObjectStorage` (`GPOE26.ServiceDefaults/Storage/ObjectStorage.cs`) supporte `Local` (écriture atomique, anti path-traversal) et `S3` (signature SigV4 compatible S3/R2/MinIO).
- `RateLimitStore` + `RateLimitStartupFilter` déjà montés via `AddServiceDefaults()`.
- OpenTelemetry (logs, métriques ASP.NET/HTTP/Runtime, traces OTLP) et `/health` + `/alive` déjà branchés via `AddServiceDefaults()`.
- **Manquant pour la V2** : corrélation métier homogène, redaction centralisée de secrets, Outbox transactionnel et bus d'événements métier (`GPOE26.Activity`), tableaux de bord coûts/SLO.

---

## 4. Critères de sortie Phase 0

- [x] Tag `v2-baseline` posé sur `master` (`d65f2ff`) et branche `feat/backend-v2-phase0` créée.
- [x] Solution compilée (`0` erreur) et 980 tests exécutés (`0` échec, 1 skip expliqué).
- [x] Inventaires réels archivés (18 projets solution + WinUI + tool, 268 endpoints, 57 `DbSet`, 98 points d'auth).
- [x] Audit NuGet exécuté (`0` vulnérabilité) et vérification de non-fuite de secrets réalisée.
- [x] PR #25 identifiée et isolée (aucune interférence).
- [x] Documents `00` à `03` et ADR fondateurs (`0001`, `0002`, `0003`, `0011`, `0012`) rédigés.
