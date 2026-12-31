# ADR-0003 — Propriété des données, identifiants et stratégie de migrations

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 0

## Contexte

Les services actuels (`User`, `GPOE26.ApiService`, `Chat`, `Cours`, `Quiz`) possèdent chacun leur base PostgreSQL dans Aspire (`userdb`, `LyceeDB`, `chatdb`, `coursdb`, `quizdb`) et maintiennent leurs tables legacy par des scripts SQL idempotents (`UserSchema.EnsureAsync`, `SiteSchema`, `EvaluationSchema`). Aspire exécute PostgreSQL 18 (`pgvector/pgvector:pg18`) tandis que la CI GitHub exécute `postgres:16`.

## Décision

1. **Frontière de données stricte** :
   - Aucun module/service ne lit ni n'écrit directement dans les tables d'un autre module (`JOIN` inter-modules interdit).
   - Les nouvelles tables V2 utilisent des noms préfixés ou un schéma PostgreSQL dédié par module (`activity`, `identity`, `models`, `agents`).
2. **Conventions de colonnes** :
   - Clés primaires `Guid` générées via **`Guid.CreateVersion7()`** (natif .NET 10) pour toutes les nouvelles entités V2.
   - Dates exclusivement en UTC (`timestamptz`).
   - Énumérations stockées en texte (`HasConversion<string>()`), jamais en entier ordinal.
   - Compatibilité SQL avec **PostgreSQL 16+** tant que la CI tourne sur PG 16 (alignement vers PG 18 planifié en CI si `pgvector` est requis en CI).
3. **Coexistence des schémas (Expand/Contract)** :
   - Les tables legacy continuent d'utiliser leurs mécanismes idempotents existants sans réécriture brutale ; l'ajout de tables V2 dans un `DbContext` existant (ex. `UserContext`) passe par des évolutions purement additives (`CREATE TABLE IF NOT EXISTS` versionnées dans `UserSchema` + tests PG réels ou migrations EF Core dédiées par module avec historique isolé).
   - Toute évolution de schéma en production suit la stratégie **expand → migrate → contract** : jamais de `EnsureCreated()` en production, sauvegarde vérifiée avant toute migration destructive.

## Conséquences

- Les tests PostgreSQL existants (`User.Tests`, `UserWorkspaceSchemaTests`) continuent de fonctionner sans rupture.
- Les nouveaux modules indépendants (`Models`, `Agents`, `Activity` projections) peuvent évoluer avec leurs propres migrations EF Core sans interférer avec les schémas historiques.
