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
| F2 | Inscription / connexion locale & refresh | `User` (`/auth/register`, `/auth/login`, `/auth/refresh`, `/auth/me`) | `GPOE26.Identity` (dans `User`) + `/api/v1/auth/*` + pont legacy | **2** | `Identity:V2Enabled` | Sécurité + migration + E2E | À venir | Après 2 releases, trafic `/auth/login` = 0 |
| F3 | Récupération compte & vérification e-mail | `User` (`AccountRecoveryEndpoints`, `AccountTokens`) | Réutilisé et durci dans `GPOE26.Identity` | **2** | `Identity:V2Enabled` | `PayerSeatsAndRecoveryTests` + sécurité | À venir | Coexistence routes |
| F4 | Connexion Google OIDC & GitHub OAuth + liaison | — (nouveau) | `GPOE26.Identity` (`/api/v1/auth/google`, `/github`, `/link`) | **2** | `Identity:OAuthEnabled` | OIDC/OAuth simulé + sécurité + E2E | À venir | — |
| F5 | Session Web Blazor & Desktop WinUI | `GPOE26.Web` (`BrowserSessionStore`), `GPOE26.Windows` | BFF HTTP `/bff/*` (cookie `HttpOnly` + CSRF) & PKCE loopback | **2** | `Identity:BffSessionEnabled` | Tests CSRF/révocation + build Windows CI | À venir | Après bascule Web & WinUI |
| F6 | Tuteur IA & conversation chat | `Chat` (`TutorEndpoints`, `TutorConversationService`, `LlmClient`, MAF) | `GPOE26.Models` (via adaptateur `LlmClient` / `IChatClient`) | **3** | `Models:GatewayEnabled` | `GPOE26.Evals` + tests routage/quotas | À venir | Après validation évals |
| F7 | Brouillons de cours & structuration IA | `Chat` (`CompatibleLlmService`), `Cours` (`LlmClient`) | `GPOE26.Models` | **3** | `Models:GatewayEnabled` | Tests intégration + évals | À venir | Après bascule |
| F8 | Génération & correction IA de quiz | `Quiz` (`Quizgeneratorservice`, `AiGradingService`, `LlmClient`) | `GPOE26.Models` | **3** | `Models:GatewayEnabled` | `Quiz.Tests` + évals | À venir | Après bascule |
| F9 | Aperçus IA d'articles scientifiques (Explorer) | `GPOE26.ApiService` (`ExplorerEndpoints`, `LlmClient`) | `GPOE26.Models` | **3** | `Models:GatewayEnabled` | Tests intégration | À venir | Après bascule |
| F10 | Clés BYOK & politiques de financement | — (nouveau) | `GPOE26.Models` (`/api/v1/model-credentials`, `/model-policies`) | **3** | `Models:ByokEnabled` | Non-fuite secrets + chiffrement + quotas | À venir | — |
| F11 | Agents tuteur, projet, article & site | `Chat` (`AgentEndpoints`, `ProjectAssistantEndpoints`, `PaperAssistantEndpoints`, `SiteAgentEndpoints`, MAF/MCP/`PythonCodeSandbox`) | `GPOE26.Agent.Execution` + `GPOE26.Agent.Worker` | **4** | `Agents:CloudExecutionEnabled` | Panne worker + reprise + sandbox + E2E | À venir | Après bascule |
| F12 | Structuration PDF asynchrone | `Cours` (`PdfStructuringWorker`, `PdfStructuringQueue`) | `GPOE26.Agent.Execution` + `IObjectStorage` | **4** | `Agents:PdfWorkerEnabled` | Tests intégration PDF | À venir | Après bascule |
| F13 | Study Studio (notes, projets, livrables, PDF) | `GPOE26.ApiService` (`StudyStudioEndpoints`, `UserStudyStudio`) | Consommateur `Identity` (`UserId`) + `Activity` + `Models` | **3–6** | — | `GPOE26.Logic.Tests` + E2E | Conservé | — |
| F14 | Espaces, classes, parents, abonnements/licences | `User` (`WorkspaceEndpoints`, `ClassroomEndpoints`, `SubscriptionEndpoints`) | `Workspaces` + `Identity` (découplage progressif des rôles scolaires des fonctions générales) | **2–6** | `Identity:V2Enabled` | `User.Tests` + tests isolation | Conservé | — |
| F15 | Analytique d'usage & suivi des coûts | — (nouveau) | `GPOE26.Activity` (`/api/v1/analytics/*`) | **5** | `Activity:AnalyticsEnabled` | Rapprochement coûts + non-fuite + permissions | À venir | — |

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
