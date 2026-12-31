# Phase 0 — Registre des risques et hypothèses

**Dernière mise à jour :** 31 décembre 2026 (`v2-baseline` / `d65f2ff`)
**Revue prévue :** à chaque porte de phase ou toutes les 2 semaines.

---

## 1. Registre des risques

| # | Risque | Impact | Prob. | Réduction / réponse | Propriétaire | État |
|---|---|---|---|---|---|---|
| R1 | Intégration Pi incertaine (protocole RPC Node, redirection LLM, isolation) | Élevé | Moyenne | Analyse initiale faite (`COMPARAISON_HARNESS_PI.md`) ; spike de 3–5 j en Phase 4 + ADR-0008 ; MAF reste le runtime par défaut | Phase 4 | Ouvert |
| R2 | Régression sur les comptes locaux existants (dont élèves sans e-mail avec `Username`) | Élevé | Moyenne | Étendre `AppUser` sans le dupliquer (`PasswordHash` nullable), réutiliser `AccountTokens`, conserver `/auth/*` + tests `User.Tests` | Phase 2 | Atténué par design |
| R3 | Dérive du périmètre (refonte UI, nouveaux domaines, paiement réel) | Élevé | Élevée | §1.2 hors périmètre explicite dans `PLAN.md` ; tout ajout part en backlog séparé | Continu | Surveillé |
| R4 | Coûts LLM plateforme non maîtrisés | Élevé | Moyenne | Politiques `PlatformFunded` vs `UserFunded`, quotas 80/100 %, arrêt d'urgence par fournisseur, jamais de repli silencieux BYOK → plateforme | Phase 3 | Ouvert |
| R5 | Fuite de clés API ou jetons (logs, traces, artefacts, réponses d'erreur) | Critique | Faible | Enveloppe AES-256-GCM (clé maître hors DB), redaction centralisée, test automatisé de non-fuite bloquant en CI | Phase 1–3 | Ouvert |
| R6 | Évasion de sandbox ou outil MCP dangereux | Critique | Faible | Conteneurs non-root, proxy egress existant (`tools/mcp-egress`), politique MCP read-only, approbations humaines expirables avec hash des arguments | Phase 4 | Ouvert |
| R7 | Outbox ou file de travaux non fiables (perte ou double exécution) | Élevé | Moyenne | Outbox transactionnel dans le `DbContext` émetteur (Phase 1), consommateurs idempotents par `EventId`, `FOR UPDATE SKIP LOCKED` + leases/fencing (Phase 4), tests d'injection de panne | Phase 1 & 4 | En cours (Phase 1) |
| R8 | Indisponibilité ou changement tarifaire d'un fournisseur LLM | Moyen | Moyenne | 2 adaptateurs (OpenAI-compatible + Anthropic), `ProviderPricing` versionné, repli contrôlé par politique | Phase 3 | Ouvert |
| R9 | Coexistence de deux mécanismes de schéma (`*Schema.EnsureAsync` legacy vs EF Core Migrations V2) | Élevé | Moyenne | ADR-0003 : schémas PostgreSQL dédiés par nouveau module + table d'historique EF isolée ; tests sur Postgres réel (CI + `PostgresFixture`) ; sauvegardes vérifiées | Phase 0–2 | Atténué par ADR-0003 |
| R10 | Conflits avec la PR #25 ouverte (`feat/phase4c-deliverable-simulations`) | Faible | Moyenne | Travail V2 isolé sur branche `feat/backend-v2-phase0` sans toucher aux composants de simulations/KaTeX de la PR #25 | Phase 0–1 | Maîtrisé |
| R11 | Conformité données personnelles et mineurs | Élevé | Moyenne | Minimisation, zéro prompt en analytics, rétention documentée (ADR-0012), consentement et droit à l'effacement < 30 j | Phase 0–5 | Ouvert |
| R12 | Vulnérabilités de dépendances / divergence PostgreSQL (PG 18 Aspire vs PG 16 CI) | Moyen | Moyenne | Audit NuGet (`dotnet list package --vulnerable`) bloquant en CI dès Phase 1 (actuellement 0 vulnérabilité) ; DDL compatible PG 16+ et alignement PG à planifier | Phase 1 | En cours |
| R13 | Cycle de vie Blazor Server vs BFF cookies `HttpOnly` | Moyen | Moyenne | Endpoints HTTP dédiés `/bff/*` dans `GPOE26.Web` hors circuit SignalR ; conservation temporaire de `BrowserSessionStore` derrière feature flag | Phase 2 | Identifié |

---

## 2. Hypothèses vérifiées / à confirmer

- **Vérifiée** : `AppUser.Id` est un `Guid`, compatible avec tous les domaines existants sans migration d'identifiants.
- **Vérifiée** : `Guid.CreateVersion7()` est disponible nativement en .NET 10.
- **Vérifiée** : `IObjectStorage` (Local + S3/R2/MinIO) est déjà implémenté dans `GPOE26.ServiceDefaults`.
- **Vérifiée** : `LlmClient` partagé extrait déjà `LlmUsage` (`prompt`, `completion`, `reasoning`, `cached`) des réponses OpenAI-compatibles.
- **À confirmer avant déploiement prod** : hébergeur cible retenu dans l'UE (ADR-0011) et volume réel cible (~5 000 comptes, 200 req LLM/min, 20 runs simultanés).
