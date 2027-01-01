# ADR-0013 — Stratégie de migration progressive et coexistence des routes

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 2

## Contexte

Plusieurs clients (`GPOE26.Web`, `GPOE26.Windows`, scripts de test, utilisateurs existants) consomment les routes `/auth/*` et les contrats legacy.

## Décision

1. **Coexistence explicite** : toutes les nouvelles routes V2 sont exposées sous `/api/v1/...` (`/api/v1/auth/*`, `/api/v1/models/*`, `/api/v1/agent-runs/*`, `/api/v1/analytics/*`) pendant que les routes existantes restent actives.
2. **Feature flags** : chaque bascule est pilotée par `V2FeatureFlags` (`FeatureFlags:*`), désactivable sans déploiement destructif.
3. **Critères de retrait legacy** : aucune route legacy n'est retirée avant : (a) migration de tous les clients, (b) tests E2E verts, (c) **2 releases consécutives** sans incident et trafic résiduel mesuré à zéro, (d) sauvegarde vérifiée.

## Conséquences

- Zéro rupture pour les utilisateurs et clients pendant les phases 2 à 6.
- La matrice `docs/backend-v2/02-migration-inventory.md` fait foi pour suivre l'état de chaque flux.
