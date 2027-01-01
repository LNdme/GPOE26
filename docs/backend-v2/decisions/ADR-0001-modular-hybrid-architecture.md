# ADR-0001 — Architecture modulaire hybride sur les hôtes existants

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 0

## Contexte

Le dépôt GPOE26 exécute déjà 5 services ASP.NET Core indépendants (`User`, `GPOE26.ApiService`, `Chat`, `Cours`, `Quiz`), un client web Blazor Server (`GPOE26.Web`) et une application WinUI 3 (`GPOE26.Windows`), orchestrés localement par .NET Aspire. Ces 5 services n'ont aucune référence `.csproj` croisée et disposent chacun d'une base PostgreSQL propre.

La V2 doit introduire quatre fondations (`Identity`, `Models`, `Agent Execution`, `Activity/Analytics`) sans créer une quarantaine de projets vides ni casser les routes et clients existants.

## Options considérées

1. **Microservices complets (~40+ projets)** : un service déployable et un projet par fournisseur LLM / sous-domaine. Rejeté : complexité opérationnelle et maintenance disproportionnées.
2. **Consolidation dans `GPOE26.ApiService` uniquement** : rapatrier Identity, Models et Activity dans `GPOE26.ApiService` et migrer toutes les URLs et bases. Rejeté : coût élevé de réadressage réseau/DB dès la Phase 1–2 et risque de régression sur `User` / `Workspaces`.
3. **Architecture modulaire hybride sur les hôtes existants (retenue)** :
   - `GPOE26.Identity` monté dans l'hôte `User` (même base `userdb`, coexistence directe `/auth/*` et `/api/v1/auth/*`, réutilisation d'`AppUser.Id` et d'`AccountTokens`).
   - BFF web dans `GPOE26.Web` via endpoints HTTP dédiés (`/bff/*`) hors circuit SignalR.
   - `GPOE26.Activity`, `GPOE26.Models.Contracts`, `GPOE26.Models`, `GPOE26.Agent.Execution` construits comme **modules bibliothèques** isolés avec leurs propres frontières et schémas PostgreSQL.
   - `GPOE26.Agent.Worker` déployé comme hôte worker autonome pour les tâches longues et sandboxes.

## Décision

Nous adoptons l'**option 3 (architecture modulaire hybride)** avec un plafond de 6 à 9 nouveaux projets utiles (hors tests) et des tests d'architecture automatisés (`GPOE26.Architecture.Tests`) garantissant l'absence de cycles et de couplages illicites.

## Conséquences

- Zéro rupture des URLs et de la topologie Aspire existante.
- Les modules bibliothèques (`Activity`, `Models`, `Agent.Execution`) restent extractibles en services autonomes ultérieurement sans réécriture du domaine.
- L'Outbox doit pouvoir s'exécuter dans le `DbContext` de chaque service émetteur (voir ADR-0002 et ADR-0003).
