# ADR-0014 — Évaluations LLM et portes de non-régression

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 3

## Contexte

Le dépôt dispose déjà du projet `GPOE26.Evals` et du dossier `evals/` (`cases`, `fixtures`, `results`).

## Décision

1. Réutiliser `GPOE26.Evals` comme socle de non-régression lors de toute bascule de modèle ou activation de `FeatureFlags:ModelsGateway` sur un parcours (tuteur, brouillon de cours, quiz, agents).
2. Comparer les résultats avant/après bascule sur les jeux d'or versionnés ; toute régression au-delà du seuil convenu bloque le passage du drapeau par défaut.
3. Ne jamais enregistrer de conversations réelles d'élèves dans `evals/` : utiliser exclusivement des cas synthétiques anonymisés.

## Conséquences

- La qualité pédagogique et la fidélité des citations/outils restent mesurées objectivement lors des changements de fournisseur ou de modèle.
