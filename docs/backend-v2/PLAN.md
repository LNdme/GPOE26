# GPOE26 Backend V2 — Plan de construction

**Version :** 1.2 (révision de la v1.1 sur baseline réelle `master` `d65f2ff`)
**Date :** 31 décembre 2026
**Statut :** Validé — construction en cours (branche `feat/backend-v2-phase0`, tag `v2-baseline`)
**Périmètre :** fondations backend V2 (identité, accès aux modèles, exécution d'agents, activité/analytique) et migration progressive des domaines existants

---

## 0. Journal des changements

### v1.1 → v1.2 (31 décembre 2026)
1. **Alignement avec `master` (`d65f2ff`, PRs #16 → #24 fusionnées)** : l'état actuel reflète les composants déjà livrés (`AccountRecoveryService` / `AccountTokens`, `LlmClient` partagé dans `ServiceDefaults`, `IObjectStorage` Local+S3, `RateLimits`, `GPOE26.Workspaces.Abstractions`, `DockerPythonSandbox`, `StudyStudioEndpoints`, `COMPARAISON_HARNESS_PI.md`, CI Windows WinUI 3, 0 vulnérabilité NuGet, 980 tests verts). Seule la PR #25 (`feat/phase4c-deliverable-simulations`) reste ouverte et indépendante.
2. **Topologie hybride actée (ADR-0001)** : `GPOE26.Identity` est hébergé dans le service `User` (sur `userdb`), le BFF web vit dans `GPOE26.Web` (endpoints HTTP hors circuit SignalR), `GPOE26.Models` et `GPOE26.Activity` sont des modules bibliothèques réutilisables (schémas PostgreSQL dédiés), et `GPOE26.Agent.Worker` est un hôte worker séparé.
3. **Identité sans duplication d'utilisateurs** : réutilisation directe de `AppUser.Id` (`Guid`, `Guid.CreateVersion7()` natif .NET 10 pour les nouveaux enregistrements) et d'`AccountTokens` (vérification e-mail / mot de passe oublié déjà existants), avec `PasswordHash` nullable pour les comptes 100 % OAuth.
4. **Model Gateway branchée sur `LlmClient` partagé** : l'interface de migration Phase 3 s'appuie sur `GPOE26.ServiceDefaults.Llm.LlmClient` (utilisé par `Chat`, `Cours`, `Quiz`, `ApiService`) et sur MAF, pas uniquement sur `Chat/ILlmService`.
5. **Outbox compatible multi-bases (ADR-0002 / ADR-0003)** : chaque service possédant sa base PostgreSQL (`userdb`, `chatdb`, `coursdb`, `quizdb`, `LyceeDB`), la table `activity.outbox_messages` vit dans le `DbContext` du service émetteur pour garantir l'atomicité transactionnelle.
6. **Stockage objet réutilisé** : les artefacts d'agents s'appuient sur `IObjectStorage` existant dans `GPOE26.ServiceDefaults.Storage` (Local + S3/R2/MinIO).
7. **Commandes & CI .NET 10** : correction de la commande de test en `dotnet test --solution GPOE26.slnx` (Microsoft.Testing.Platform via `global.json`) et alignement PostgreSQL (CI vs Aspire).

### v1.0 → v1.1 (22 décembre 2026)
- Périmètre explicite, architecture allégée (~8–12 projets), séquençage corrigé (Outbox en Phase 1, migration continue dès Phase 2), coexistence legacy `/auth/*`, recommandations par défaut + ADR, NFR/STRIDE/conformité, états des runs, évals et DoD.

---

## 1. Résumé exécutif

GPOE26 est un environnement neutre d'études, de recherche et de création assisté par l'IA. Le backend V2 fournit des fondations communes à toutes ces activités :

1. **Identité unifiée** : compte GPOE26 indépendant des fournisseurs (`AppUser.Id`), connexion Google, GitHub et identifiants locaux coexistants ;
2. **Accès aux modèles centralisé** : financement GPOE26 et BYOK (*Bring Your Own Key*), sans jamais exposer une clé au client ;
3. **Exécution persistante d'agents** dans le cloud, indépendante de la connexion du client ;
4. **Collecte fiable** des événements (Outbox transactionnel) et des consommations pour comprendre l'usage et les coûts ;
5. **Architecture modulaire hybride** appuyée sur les services existants (`User`, `Chat`, `Cours`, `Quiz`, `GPOE26.ApiService`, `GPOE26.Web`) sans explosion du nombre de projets.

### 1.1 Ce que la V2 livre
- Connexion Google, GitHub ou compte local existant, liaison multi-fournisseurs, sessions renouvelables et révocables (BFF cookie `HttpOnly` pour Web, OAuth PKCE + refresh tournant pour Windows/API).
- Point unique d'accès LLM (`GPOE26.Models`) choisissant le fournisseur, appliquant la politique de financement (plateforme ou BYOK), et enregistrant usage et coût avec tarifs versionnés.
- Tâches d'agents persistantes après déconnexion, annulables, reprenables, soumises à approbation humaine, et exécutées en sandbox isolée.
- Événements métier émis exactement une fois via Outbox, avec séparation stricte `PlatformFunded` vs `UserFunded`.
- Migration progressive des flux existants (tuteur/chat, quiz, agents, PDF, studio, explorer) sans perte de données ni coupure de routes.

### 1.2 Hors périmètre de la V2
- Refonte complète UI/UX au-delà des écrans d'authentification / clés BYOK / suivi de runs.
- Application mobile native, marketplace, facturation/paiement réel automatisé, portabilité Pronote/EcoleDirecte.
- Création de nouveaux projets/bases pour `Knowledge`, `Research`, `Creation`, `Projects` avant besoin validé.
- RAG/vector store générique, fine-tuning, multi-région, découpage microservices supplémentaire.
- Réécriture des moteurs scolaires existants (la V2 les rend *optionnels* et *découplés*).

### 1.3 Principes non négociables
- L'identité GPOE26 (`UserId` UUID) ne dépend ni d'un e-mail ni d'un fournisseur externe.
- Aucune clé API fournisseur n'est jamais exposée au client après enregistrement ni journalisée.
- Dépenses GPOE26 (`PlatformFunded`) et utilisateur (`UserFunded`) ne sont jamais confondues.
- La durée de vie d'un agent ne dépend pas d'une requête HTTP ni d'un circuit Blazor.
- Exécutions d'agents isolées (non-root, limites ressources, egress filtré).
- Aucun contenu de prompt/réponse dans les événements ou analytics par défaut.
- Aucun rôle scolaire requis pour accéder aux fonctionnalités générales.
- Coexistence systématique : aucune route legacy supprimée avant mesure du trafic résiduel nul sur 2 releases.
- Le plus petit mécanisme qui satisfait le besoin ; toute frontière est testée automatiquement.

---

## 2. État actuel vérifié (baseline `v2-baseline` / `d65f2ff`)

Voir le rapport détaillé dans [00-current-state-audit.md](./00-current-state-audit.md) et la cartographie dans [01-dependency-map.md](./01-dependency-map.md).

- **Solution** : `GPOE26.slnx` déclare **18 projets** (`net10.0`, SDK `10.0.115`) ; `GPOE26.Windows` (WinUI 3) est dans `GPOE26.Windows.slnx` (validé en CI sur `windows-latest`) ; `tools/GpoeMcpTestServer` est un utilitaire de test MCP.
- **Services existants** : `User`, `Cours`, `Chat`, `Quiz`, `GPOE26.ApiService` (explorer arXiv, plans, site, Study Studio), `GPOE26.Web` (Blazor Interactive Server), `GPOE26.UI` (composants Razor), `GPOE26.AppHost` (Aspire 13.6.5), `GPOE26.ServiceDefaults`.
- **Bases & schémas** : 1 serveur PostgreSQL 18 (`pgvector/pgvector:pg18`) dans Aspire avec 5 bases (`userdb`, `coursdb`, `LyceeDB`, `quizdb`, `chatdb`) ; scripts idempotents `*Schema.EnsureAsync` au démarrage (migrations EF anciennes non exécutées au boot).
- **Briques déjà existantes à réutiliser** :
  - `AccountRecoveryEndpoints` / `AccountRecoveryService` / `AccountTokens` (mot de passe oublié + vérification e-mail) ;
  - `GPOE26.Workspaces.Abstractions` + `Workspaces`, `WorkspaceMemberships`, `WorkspaceRoleGrants` ;
  - `GPOE26.ServiceDefaults.Llm.LlmClient` (client OpenAI-compatible multi-modèles avec repli, streaming et extraction `LlmUsage`) ;
  - `GPOE26.ServiceDefaults.Storage.IObjectStorage` (disque local + S3/R2/MinIO) ;
  - `GPOE26.ServiceDefaults.RateLimits` ;
  - `GPOE26.Agent.Abstractions`, `Runtime.Maf`, `Runtime.Mcp` (Docker + egress), `DockerPythonSandbox` ;
  - `GPOE26.Evals` + `evals/` ; `COMPARAISON_HARNESS_PI.md`.
- **Baseline qualité** : `dotnet build` **0 erreur** ; `dotnet test --solution GPOE26.slnx --filter "Category!=Integration"` **980 réussis / 0 échec / 1 ignoré** ; `dotnet list package --vulnerable --include-transitive` **0 paquet vulnérable**.

---

## 3. Architecture cible (hybride modulaire)

```text
Clients : GPOE26.Web (Blazor Server + BFF HTTP) │ GPOE26.Windows (WinUI 3, PKCE) │ API
                        │
        ┌───────────────┼──────────────────────┬───────────────────┐
        ▼               ▼                      ▼                   ▼
   User (+Identity)   GPOE26.ApiService      Chat / Cours / Quiz  GPOE26.Agent.Worker
   [userdb]           [LyceeDB]              [chat/cours/quizdb]  [agents schema]
     ├─ Identity V2     ├─ Explorer / Studio   └─ consomment :      ├─ IJobQueue (PG)
     ├─ Workspaces      └─ Site / Plans           • GPOE26.Models   ├─ MAF / MCP / (Pi)
     └─ Outbox                                    • Agent.Execution └─ Sandbox Docker
                                                  • GPOE26.Activity (Outbox local)
                        │
                        ▼
       PostgreSQL (schémas par module) │ IObjectStorage (S3/Local) │ OTel
```

### Structure cible des nouveaux projets (6 à 9 projets max, hors tests)

- `GPOE26.Activity/` *(Phase 1)* — Enveloppe d'événements v1, catalogue, entité/store Outbox réutilisable par `DbContext`, dispatch idempotent, projections Analytics (Phase 5).
- `GPOE26.Architecture.Tests/` *(Phase 1)* — Tests d'architecture vérifiant les dépendances entre projets/modules et l'absence de cycles ou d'accès croisés.
- `GPOE26.Identity/` *(Phase 2)* — Domaine, services OIDC Google / OAuth GitHub, liaison, sessions/refresh tokens, audit — monté dans l'hôte `User` (même base `userdb`, coexistence directe `/auth/*` + `/api/v1/auth/*`).
- `GPOE26.Models.Contracts/` & `GPOE26.Models/` *(Phase 3)* — Contrats LLM, catalogue, routage, BYOK chiffré (enveloppe AES-256-GCM), pricing versionné, quotas, adaptateurs OpenAI-compatible & Anthropic.
- `GPOE26.Agent.Execution/` & `GPOE26.Agent.Worker/` *(Phase 4)* — Runs persistants, machine à états, `IJobQueue` PostgreSQL (`SKIP LOCKED`), leases/heartbeats, approbations, SSE, intégration `IObjectStorage` et sandboxes.

---

## 4. Décisions actées et ADR

| # | Sujet | Décision retenue | Phase | ADR |
|---|---|---|---|---|
| 1 | Topologie modulaire | Hybride sur les hôtes existants (`Identity` dans `User`, BFF dans `GPOE26.Web`, modules bibliothèques + `Agent.Worker`) | 0 | ADR-0001 |
| 2 | Observabilité & Outbox | OpenTelemetry étendu + Outbox transactionnel dans le `DbContext` émetteur + enveloppe v1 | 0–1 | ADR-0002 |
| 3 | Propriété des données & migrations | Schéma PostgreSQL par nouveau module, `Guid.CreateVersion7()` natif .NET 10, migrations EF Core dédiées pour les nouveaux modules (coexistence avec `*Schema.EnsureAsync` legacy) | 0 | ADR-0003 |
| 4 | Sessions clientes | Web = BFF HTTP dans `GPOE26.Web` (`/bff/*`, cookie `HttpOnly; Secure; SameSite=Lax`, CSRF) ; Windows/API = OAuth PKCE + JWT court + refresh tournant | 2 | ADR-0005 |
| 5 | BYOK & quotas | Niveau utilisateur au MVP (`UserProviderCredentials`), budget quotidien/mensuel (80 % alerte, 100 % blocage), jamais de repli silencieux BYOK → plateforme | 3 | ADR-0006 |
| 6 | Fournisseurs LLM | 2 adaptateurs au MVP : OpenAI-compatible (OpenRouter/OpenAI/local) + Anthropic ; pas d'entraînement sur données API | 3 | ADR-0007 |
| 7 | Runtime Pi | Sidecar externe derrière `IAgentRuntime` (voir `COMPARAISON_HARNESS_PI.md`) ; spike 3–5 j en Phase 4 avant intégration | 4 | ADR-0008 |
| 8 | File de travaux | Table PostgreSQL + `FOR UPDATE SKIP LOCKED` derrière `IJobQueue` | 4 | ADR-0009 |
| 9 | Stockage objet | Réutilisation de `IObjectStorage` existant (`GPOE26.ServiceDefaults.Storage`, Local + S3/R2/MinIO) | 4 | ADR-0010 |
| 10 | Déploiement & résidence | Conteneurs sur hébergeur unique (UE par défaut), Aspire en local, PITR 7 j, RPO 24 h / RTO 4 h | 0 | ADR-0011 |
| 11 | Rétention & confidentialité | Événements bruts 90 j, agrégats 24 mois, artefacts 30 j, logs/tentatives 30 j, suppression RGPD < 30 j | 0 | ADR-0012 |
| 12 | Migration & coexistence | Double route `/auth/*` + `/api/v1/auth/*`, feature flags par flux, retrait après 2 releases + trafic résiduel nul | 2 | ADR-0013 |
| 13 | Qualité LLM | Jeux d'or dans `GPOE26.Evals` / `evals/` bloquants avant bascule d'un flux migré | 3 | ADR-0014 |
| 14 | Accès analytics | Permission dédiée (`analytics.read`), distincte des rôles scolaires | 5 | ADR-0015 |

---

## 5. Exigences non fonctionnelles, sécurité et gouvernance

Les exigences de la v1.1 (NFR §5, STRIDE / enveloppe AES-256-GCM / sandbox / conformité §6, conventions API RFC 9457 / `Idempotency-Key` / SSE §8, stratégie de tests §10, observabilité §11, DoD §9.7) restent intégralement en vigueur, avec les précisions suivantes :
- **Identifiants** : `Guid.CreateVersion7()` natif .NET 10 pour toutes les nouvelles entités V2.
- **Validation des options** : `AddOptions<T>().BindConfiguration(...).ValidateDataAnnotations().ValidateOnStart()`.
- **CI** : exécution systématique de `GPOE26.Architecture.Tests`, `dotnet list GPOE26.slnx package --vulnerable --include-transitive` et contrôle de secrets.

---

## 6. Phases de construction et avancement

| Phase | Objectif | Dépend de | État |
|---|---|---|---|
| **0** | Audit réel, baseline `v2-baseline`, matrice de migration, registre de risques, ADR fondateurs | — | **Livré** |
| **1** | Socle technique : conventions, `GPOE26.Architecture.Tests`, `GPOE26.Activity` (Outbox + enveloppe v1), feature flags, tranche verticale (`user.logged_in.v1` / `user.registered.v1`), CI durcie | 0 | **Livré** |
| **2** | Identity V2 (dans `User` + BFF dans `GPOE26.Web`) : Google OIDC, GitHub OAuth, liaison, sessions/refresh tournants, coexistence `/auth/*`, réutilisation `AccountTokens` | 1 | **Livré** |
| **3** | Model Gateway hybride (`GPOE26.Models`) : OpenAI-compatible + Anthropic, BYOK chiffré, quotas/pricing, branchement derrière `GatewayLlmService` + endpoints `/api/v1/models/*` | 1, 2 | **Livré** |
| **4** | Agent Execution cloud (`Agent.Execution` + `Agent.Worker`) : file PG `SKIP LOCKED`, leases/heartbeats, approbations, SSE, `IObjectStorage`, Aspire | 1, 3 | **Livré** |
| **5** | Activity & Analytics : projections `ActivityEvents`, agrégats quotidiens, rapprochement coûts `PlatformFunded` vs `UserFunded`, endpoints `/api/v1/analytics/*`, rétention | 1, 3, 4 | **Livré** |
| **6** | Coexistence instrumentée (`LegacyRouteUsageStartupFilter`), runbooks d'exploitation (`06-runbooks-and-decommission.md`) et retrait planifié après 2 releases sans trafic résiduel | 2–5 | **Coexistence active (prêt pour retrait conditionnel)** |

---

## Annexe A — Commandes de baseline vérifiées (.NET 10 / MTP)

```bash
git status --short && git branch --show-current && git log --oneline -5
dotnet --info
dotnet sln GPOE26.slnx list
dotnet restore GPOE26.slnx
dotnet build GPOE26.slnx --no-restore
dotnet test --solution GPOE26.slnx --no-build --no-restore --filter "Category!=Integration"
dotnet list GPOE26.slnx package --vulnerable --include-transitive
```
