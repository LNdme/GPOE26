# Phase 0 — Matrice d'inventaire et de migration

**Statut :** Initialisée sur `v2-baseline` (`d65f2ff`) — mise à jour obligatoire à chaque porte de phase.

---

## 1. Règles de coexistence et de retrait

- Aucune route legacy (`/auth/*`, `/cours/*`, `/tutor/*`, `/quiz/*`, `/api/*`) n'est supprimée avant la bascule complète et vérifiée du flux.
- Chaque flux migré est protégé par un **feature flag** explicite, par défaut sur le comportement existant jusqu'à validation.
- Critères de retrait d'une route legacy : **tests E2E verts + 2 releases consécutives sans incident + trafic résiduel mesuré à 0 + sauvegarde vérifiée**.

---

## 2. Matrice des flux

| # | Flux utilisateur | Routes / composants actuels | Module / cible V2 | Phase | Feature flag | Tests / vérifications | Statut | Retrait legacy |
|---|---|---|---|---|---|---|---|---|
| F1 | Événements de connexion / inscription (tranche verticale) | `User` (`/auth/login`, `/auth/register`) | `GPOE26.Activity` (Outbox) | **1** | `FeatureFlags:ActivityOutbox` | Unitaires + panne Outbox + intégration Postgres | **Livré (Phase 1)** | N/A (additif) |
| F2 | Inscription / connexion locale & refresh | `User` (`/auth/register`, `/auth/login`, `/auth/refresh`, `/auth/me`) | `GPOE26.Identity` (dans `User`) + `/api/v1/auth/*` + pont legacy | **2** | `FeatureFlags:IdentityV2` | `IdentityV2SecurityTests` + `IdentityV2PostgresTests` | **Livré (coexistence active)** | Retrait après 2 releases & `gpoe26.legacy.route.hits` = 0 |
| F3 | Récupération compte & vérification e-mail | `User` (`AccountRecoveryEndpoints`, `AccountTokens`) | Réutilisé et durci dans `GPOE26.Identity` | **2** | `FeatureFlags:IdentityV2` | `PayerSeatsAndRecoveryTests` + sécurité | **Livré (réutilisé)** | Coexistence routes |
| F4 | Connexion Google OIDC & GitHub OAuth + liaison | — (nouveau) | `GPOE26.Identity` (`/api/v1/auth/{provider}/start`, `/callback`, `/link`) | **2** | `FeatureFlags:IdentityOAuth` | `IdentityV2SecurityTests` (OIDC/PKCE/state/nonce) | **Livré (Phase 2)** | — |
| F5 | Session Web Blazor & Desktop WinUI | `GPOE26.Web` (`BrowserSessionStore`), `GPOE26.Windows` | BFF HTTP `/bff/*` (cookie `HttpOnly` + CSRF) & PKCE loopback | **2** | `FeatureFlags:IdentityBffSession` | BFF HTTP endpoints + build solution | **Livré (coexistence BFF)** | Après bascule clients Web & WinUI |
| F6 | Tuteur IA & conversation chat | `Chat` (`TutorEndpoints`, `TutorConversationService`, `LlmClient`, MAF) | `GPOE26.Models` (`IModelGatewayClient`) | **3** | `FeatureFlags:ModelsGateway` | `ModelsGatewayTests` + `GPOE26.Evals` | **Prêt (drapeau disponible)** | Après validation évals |
| F7 | Brouillons de cours & structuration IA | `Chat` (`CompatibleLlmService` → `GatewayLlmService`), `Cours` (`LlmClient`) | `GPOE26.Models` | **3** | `FeatureFlags:ModelsGateway` | `ModelsGatewayTests` + `GatewayLlmService` | **Livré (coexistence)** | Après 2 releases & `legacy.chat.draft` = 0 |
| F8 | Génération & correction IA de quiz | `Quiz` (`Quizgeneratorservice`, `AiGradingService`, `LlmClient`) | `GPOE26.Models` | **3–6** | `FeatureFlags:ModelsGateway` | `Quiz.Tests` + évals | En coexistence | Après bascule |
| F9 | Aperçus IA d'articles scientifiques (Explorer) | `GPOE26.ApiService` (`ExplorerEndpoints`, `LlmClient`) | `GPOE26.Models` | **3–6** | `FeatureFlags:ModelsGateway` | Tests intégration | En coexistence | Après bascule |
| F10 | Clés BYOK & politiques de financement | — (nouveau) | `GPOE26.Models` (`/api/v1/model-credentials`, `/model-policies`, `/usage/me`) | **3** | `FeatureFlags:ModelsByok` | `ModelsGatewayTests` (AES-256-GCM, non-fuite, quotas) | **Livré (Phase 3)** | — |
| F11 | Agents tuteur, projet, article & site | `Chat` (`AgentEndpoints`, MAF/MCP/`PythonCodeSandbox`) | `GPOE26.Agent.Execution` (`/api/v1/agent-runs/*`, SSE) + `GPOE26.Agent.Worker` | **4** | `FeatureFlags:AgentsCloudExecution` | `AgentExecutionTests` (leases/fencing/approvals/SSE) | **Livré (Phase 4)** | Après bascule clients |
| F12 | Structuration PDF asynchrone | `Cours` (`PdfStructuringWorker`, `PdfStructuringQueue`) | `GPOE26.Agent.Execution` + `IObjectStorage` | **4–6** | `FeatureFlags:AgentsCloudExecution` | `AgentExecutionTests` + `IObjectStorage` | Prêt pour bascule | Après bascule |
| F13 | Study Studio (notes, projets, livrables, PDF) | `GPOE26.ApiService` (`StudyStudioEndpoints`, `UserStudyStudio`) | Consommateur `Identity` (`UserId`) + `Activity` + `Models` | **3–6** | — | `GPOE26.Logic.Tests` + E2E | Conservé | — |
| F14 | Espaces, classes, parents, abonnements/licences | `User` (`WorkspaceEndpoints`, `ClassroomEndpoints`, `SubscriptionEndpoints`) | `Workspaces` + `Identity` | **2–6** | `FeatureFlags:IdentityV2` | `User.Tests` (20/20 Postgres) | Conservé | — |
| F15 | Analytique d'usage & suivi des coûts | — (nouveau) | `GPOE26.Activity` (`/api/v1/analytics/*`, `analytics.read`, rétention ADR-0012) | **5** | `FeatureFlags:Analytics` | `ActivityAnalyticsTests` (rapprochement, RGPD, permissions) | **Livré (Phase 5)** | — |

---

## 3. Flux existants à préserver impérativement (liste de non-régression)

1. Parcours d'inscription/connexion local (e-mail ou username sans e-mail pour les élèves entrés par code personnel `GP-…`).
2. Vérification d'e-mail et réinitialisation de mot de passe (`AccountRecoveryEndpoints`).
3. Sélection et validation d'espace de travail (`Personal`, `Family`, `Organization`) et casquettes (`HatRules`).
4. Tuteur IA avec streaming MAF, mémoire d'agents et citations `[p. N]` sur PDF.
5. Study Studio : synchronisation notes/projets, import PDF, exports de livrables, lecteur split-screen (Web & Windows).
6. Explorer arXiv, recommandations et profils chercheurs.
7. Import/structuration PDF de cours, génération et correction IA de quiz.
8. Sandbox MCP read-only (grants + egress) et sandbox Python Docker.
