# Phase 0 — Cartographie des dépendances et statut des projets

**Référence :** `v2-baseline` (`d65f2ff`, 31 décembre 2026)

---

## 1. Graphe réel des références entre projets (20 `.csproj`)

```mermaid
flowchart TD
    AppHost["GPOE26.AppHost (Aspire)"]
    Web["GPOE26.Web (Blazor Server)"]
    Win["GPOE26.Windows (WinUI 3)"]
    UI["GPOE26.UI (Razor Lib)"]

    User["User (API)"]
    Api["GPOE26.ApiService (API)"]
    Chat["Chat (API)"]
    Cours["Cours (API)"]
    Quiz["Quiz (API)"]

    SD["GPOE26.ServiceDefaults"]
    WS["GPOE26.Workspaces.Abstractions"]
    AA["GPOE26.Agent.Abstractions"]
    MAF["GPOE26.Agent.Runtime.Maf"]
    MCP["GPOE26.Agent.Runtime.Mcp"]
    Evals["GPOE26.Evals"]

    AppHost --> User & Api & Chat & Cours & Quiz & Web
    Web --> SD & UI
    Win --> UI

    User --> SD & WS & AA
    Api --> SD
    Cours --> SD & WS
    Quiz --> SD & WS
    Chat --> SD & WS & AA & MAF & MCP

    MAF --> AA
    MCP --> AA & WS
    Evals --> SD
```

### Constat positif majeur
Les 5 services métier (`User`, `GPOE26.ApiService`, `Chat`, `Cours`, `Quiz`) n'ont **aucune référence de projet croisée entre eux** et **aucun cycle**. Ils communiquent uniquement par HTTP et ne partagent que les bibliothèques transverses (`ServiceDefaults`, `Workspaces.Abstractions`, `Agent.*`).

---

## 2. Inventaire et décision V2 par projet

| Projet | Dans `GPOE26.slnx` | Type | Décision V2 | Justification / Action |
|---|---|---|---|---|
| `GPOE26.AppHost` | Oui | Orchestration Aspire | **Conserver & étendre** | Ajouter `GPOE26.Agent.Worker` (Phase 4) et options V2 (feature flags, OAuth dev) |
| `GPOE26.ServiceDefaults` | Oui | Socle transverse | **Conserver & étendre** | Conserver OTel, health, `IObjectStorage`, `RateLimits`, `JwtSigningKey` ; ajouter conventions d'erreurs, corrélation, feature flags ; migrer `LlmClient` derrière la Gateway en Phase 3 |
| `GPOE26.Workspaces.Abstractions` | Oui | Contrats partagés | **Conserver** | Socle multi-espaces déjà en place et consommé par 4 services |
| `User` | Oui | Service API | **Adapter (hôte Identity V2)** | Héberge `GPOE26.Identity`, garde `/auth/*` en coexistence, ajoute `/api/v1/auth/*`, réutilise `AppUser.Id` et `AccountTokens`, émet événements Outbox dès Phase 1 |
| `GPOE26.ApiService` | Oui | Service API | **Conserver & adapter** | Conserve Explorer arXiv, Study Studio, site/plans ; basculer ses appels LLM vers `Models` en Phase 3 |
| `Chat` | Oui | Service API | **Conserver & adapter** | Premier consommateur migré de `Models` (Phase 3) puis `Agent.Execution` (Phase 4) |
| `Cours` | Oui | Service API | **Conserver & adapter** | Migrer `LlmClient` vers `Models` (Phase 3) et `PdfStructuringWorker` vers `Agent.Execution` (Phase 4) |
| `Quiz` | Oui | Service API | **Conserver & adapter** | Migrer génération/correction IA vers `Models` (Phase 3) |
| `GPOE26.Agent.Abstractions` | Oui | Contrats agents | **Conserver & étendre** | Étendre pour les runs persistants, approbations et événements séquencés (Phase 4) |
| `GPOE26.Agent.Runtime.Maf` | Oui | Runtime agent | **Conserver** | Runtime de référence pour `GPOE26.Agent.Worker` |
| `GPOE26.Agent.Runtime.Mcp` | Oui | Sandbox MCP | **Conserver & durcir** | Durcir sandbox/egress (Phase 4) |
| `GPOE26.Evals` | Oui | Qualité LLM | **Conserver & intégrer** | Brancher comme porte de non-régression pour les migrations LLM Phase 3+ |
| `GPOE26.UI` | Oui | Bibliothèque Razor | **Conserver & adapter** | Adapter l'UI d'auth/clés BYOK/suivi de runs en Phases 2–4 |
| `GPOE26.Web` | Oui | Client Blazor Server | **Adapter (BFF Web)** | Ajouter endpoints BFF `/bff/*` (cookie `HttpOnly` + CSRF) en Phase 2 |
| `GPOE26.Windows` | Non (`GPOE26.Windows.slnx`) | Client WinUI 3 | **Conserver & adapter** | Ajouter OAuth PKCE navigateur système + loopback/URI en Phase 2 |
| `GPOE26.Logic.Tests` | Oui | Tests unitaires | **Conserver** | 778 tests rapides, sans DB |
| `GPOE26.Tests` | Oui | Tests services/agents | **Conserver** | Tests MCP, MAF, WorkspaceSchema, Aspire |
| `User.Tests` | Oui | Tests `User` + PG | **Conserver & étendre** | Ajouter tests d'intégration Outbox et Identity V2 |
| `Quiz.Tests` | Oui | Tests `Quiz` | **Conserver** | 47 tests unitaires |
| `tools/GpoeMcpTestServer` | Non | Outil de test MCP | **Conserver** | Utilisé par les tests sandbox MCP |

---

## 3. Règles de dépendances imposées par `GPOE26.Architecture.Tests` (Phase 1)

1. **Isolation stricte des services hôtes** : `User`, `Chat`, `Cours`, `Quiz`, `GPOE26.ApiService` ne doivent jamais se référencer entre eux.
2. **Pureté des couches Contrats / Abstractions** : `GPOE26.Agent.Abstractions`, `GPOE26.Workspaces.Abstractions` et futurs `*.Contracts` ne référencent aucun service hôte, ni EF Core, ni ASP.NET Core MVC/Server.
3. **Isolation du module `GPOE26.Activity`** : ne dépend d'aucun service métier (`User`, `Chat`, `Cours`, `Quiz`, `GPOE26.ApiService`, `GPOE26.Web`, `GPOE26.UI`).
4. **Absence de dépendance UI → Backend** : `GPOE26.UI` et `GPOE26.Web` ne référencent aucun service API (`User`, `Chat`, `Cours`, `Quiz`, `GPOE26.ApiService`) — communication exclusivement HTTP.
5. **Aucun cycle** dans le graphe des références `.csproj` de `GPOE26.slnx`.
