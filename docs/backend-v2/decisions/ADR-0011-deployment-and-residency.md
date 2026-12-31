# ADR-0011 — Déploiement, secrets, sauvegardes et résidence des données

- **Statut :** Accepté (défaut Phase 0, hébergeur final à confirmer avant mise en production V2)
- **Date :** 31 décembre 2026
- **Phase :** Phase 0

## Contexte

Le projet utilise .NET Aspire pour l'orchestration locale (`GPOE26.AppHost`). Pour la production V2, il faut fixer des objectifs réalistes de déploiement, de continuité d'activité et de résidence des données.

## Décision

1. **Modèle de déploiement** :
   - .NET Aspire est réservé au développement local et aux tests d'intégration.
   - La production s'appuie sur des **conteneurs OCI** déployés sur un hébergeur unique (Azure Container Apps, Fly.io ou VPS durci Docker Compose). Pas de multi-région en V2.
   - Le sandbox MCP / exécution de code d'agents tourne sur un hôte isolé (Docker rootless ou VM dédiée, jamais avec accès au socket Docker rootful de l'hôte applicatif).
2. **Résidence & sous-traitants** :
   - Hébergement principal en **Union Européenne** par défaut (à confirmer selon la base utilisateurs cible).
   - Sous-traitants documentés (hébergeur, fournisseurs LLM OpenAI-compatible/Anthropic, stockage objet S3/R2). Choix d'offres API **sans entraînement sur les données client** (zero-data-retention / no-training).
3. **Secrets & sauvegardes** :
   - Aucun secret versionné dans Git ; tous les secrets (`Jwt:Key`, clé maître enveloppe BYOK, secrets OAuth, clés LLM plateforme, chaînes de connexion) proviennent du coffre/secret manager de l'hébergeur.
   - Sauvegardes PostgreSQL quotidiennes + **PITR 7 jours** ; objectifs initiaux **RPO ≤ 24 h / RTO ≤ 4 h** ; test de restauration trimestriel consigné.

## Conséquences

- Les services doivent lire 100 % de leur configuration sensible via `IConfiguration` / variables d'environnement avec validation au démarrage (`ValidateOnStart`).
- Chaque déploiement est reproductible par image conteneur + contrôle des dépendances vulnérables en CI.
