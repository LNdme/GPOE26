# ADR-0010 — Stockage objet des artefacts d'agents (réutilisation IObjectStorage)

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 4

## Contexte

Le dépôt dispose déjà de `IObjectStorage` dans `GPOE26.ServiceDefaults/Storage/ObjectStorage.cs`, prenant en charge le disque local (développement, écriture atomique anti path-traversal) et tout stockage compatible S3 (AWS S3, Cloudflare R2, MinIO, OVH).

## Décision

1. Les artefacts produits par les runs d'agents sont stockés via `IObjectStorage` existant sous le préfixe `agent-runs/{runId}/{artifactId}`.
2. La table `agents.AgentRunArtifacts` conserve les métadonnées (`Kind`, `StorageKey`, `ContentType`, `SizeBytes`, `Sha256`, `CreatedAt`).
3. Aucun secret d'environnement ou clé API n'est écrit dans un artefact ; la rétention par défaut est de 30 jours (ADR-0012).

## Conséquences

- Zéro duplication d'infrastructure S3 ; bascule transparente local ↔ S3/R2/MinIO par configuration `Storage:*`.
