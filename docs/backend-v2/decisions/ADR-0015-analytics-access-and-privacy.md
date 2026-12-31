# ADR-0015 — Gouvernance des accès Analytics et confidentialité des rapports

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 5

## Contexte

Les endpoints `/api/v1/analytics/*` exposent des indicateurs globaux de plateforme (inscriptions, connexions, volumes modèles, runs d'agents et coûts `PlatformFunded` vs `UserFunded`).

## Décision

1. **Permission dédiée** : l'accès aux rapports globaux `/api/v1/analytics/*` exige une permission plateforme dédiée (`permission = analytics.read` ou droit `admin = true`). Les rôles métier scolaires (`Student`, `Teacher`, `Parent`) ne donnent **jamais** accès aux analytics globaux.
2. **Accès individuel** : un utilisateur authentifié consulte uniquement sa propre consommation via `/api/v1/models/usage/me`.
3. **Agrégats recalculables et sans données sensibles** : `AnalyticsDailyAggregates` et `LLMUsageDailyAggregates` sont intégralement recalculables depuis `activity.ActivityEvents`, séparent toujours `PlatformFunded` et `UserFunded`, et ne contiennent ni prompts, ni réponses, ni identifiants personnels.
4. **Rétention automatisée (ADR-0012)** : purge des événements bruts > 90 j, conservation des agrégats anonymisés 24 mois, et propagation d'effacement RGPD (`EraseUserDataAsync`).

## Conséquences

- Aucun risque de fuite croisée entre utilisateurs ou d'exposition de coûts plateforme via un rôle scolaire.
- Les chiffres d'usage et de coûts sont auditables et rapprochables avec les relevés fournisseurs.
