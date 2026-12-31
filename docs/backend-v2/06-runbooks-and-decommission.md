# Runbooks d'exploitation et procédure de retrait legacy (Phase 6)

## 1. Panne fournisseur LLM et bascule
1. Confirmer le taux d'erreur fournisseur via les traces OTel (`Models.Gateway`) et `/api/v1/analytics/costs`.
2. Pour couper les dépenses plateforme en urgence : activer `Models:Gateway:EmergencyPlatformKillSwitch=true`.
3. Pour basculer vers le second fournisseur (OpenAI-compatible ↔ Anthropic) : désactiver l'entrée dans `models.ModelProviders` (`Enabled = false`) ou changer `Models:Gateway:DefaultProviderCode` et redémarrer.
4. Pour revenir sur l'ancien client sur `Chat` : passer `FeatureFlags:ModelsGateway=false` (rollback immédiat).

## 2. Saturation de la file d'agents (`agents.AgentRuns`)
1. Inspecter les runs en `Queued` ou `Running` dont `LeaseExpiresAt < now()`.
2. Vérifier la santé de `GPOE26.Agent.Worker` et augmenter le nombre d'instances horizontales (`FOR UPDATE SKIP LOCKED` supporte plusieurs workers concurrents).
3. Vérifier les runs passés en `Failed` ou `TimedOut` et les événements `run.lease_reclaimed`.

## 3. Clé compromise et rotation de la clé maître BYOK
1. **Clé utilisateur BYOK compromise** : révoquer via `DELETE /api/v1/model-credentials/{id}` (émet `model.credential.revoked.v1`) puis faire révoquer la clé chez le fournisseur externe.
2. **Rotation de clé maître (`Models:Encryption:MasterKeys`)** :
   - Ajouter la nouvelle clé `v2` dans `Models:Encryption:MasterKeys:v2` tout en gardant `v1`.
   - Passer `Models:Encryption:ActiveKeyVersion=v2` (toutes les nouvelles clés utilisent `v2`).
   - Exécuter un lot de ré-enveloppement via `IKeyEnvelopeEncryptor.RewrapDek(row.EncryptedEnvelope, "v2")` sur `models.UserProviderCredentials`.
   - Une fois 0 ligne restante en `v1`, retirer `v1` du coffre de secrets.

## 4. Restauration de base PostgreSQL (RPO ≤ 24 h / RTO ≤ 4 h)
1. Provisionner une base cible propre à partir de la sauvegarde PITR (7 jours).
2. Exécuter le démarrage à froid en lecture/test pour vérifier `UserSchema.EnsureAsync` et `TutorSchema.EnsureAsync`.
3. Contrôler le comptage des tables critiques (`AppUsers`, `identity.*`, `models.*`, `agents.*`, `activity.*`).
4. Consigner l'exercice trimestriel (durée, point de restauration, anomalie éventuelle).

## 5. Demande RGPD de suppression de compte (< 30 jours)
1. Révoquer toutes les sessions (`IdentitySessionService.RevokeAllUserSessionsAsync`).
2. Révoquer toutes les clés BYOK (`models.UserProviderCredentials`) et supprimer les identités externes (`identity.ExternalIdentities`).
3. Propager l'effacement sur l'activité via `ActivityRetentionService.EraseUserDataAsync(userId)` (anonymise `UserId` sur `activity.ActivityEvents` et `OutboxMessages` tout en préservant les agrégats anonymisés).
4. Purger les artefacts d'agents de l'utilisateur dans `IObjectStorage`.

## 6. Incident de sécurité (vol de refresh token / évasion sandbox)
1. Si réutilisation d'un refresh token détectée (`refresh_token_reuse_detected` dans `identity.IdentityAuditLog`) : la session est déjà révoquée automatiquement ; notifier l'utilisateur et proposer une réinitialisation de mot de passe.
2. En cas de comportement suspect d'un agent : annuler le run (`POST /api/v1/agent-runs/{id}/cancel`), révoquer les grants MCP de l'espace et inspecter les journaux du proxy egress (`tools/mcp-egress`).

## 7. Checklist de retrait d'une route legacy (ADR-0013)
Avant de supprimer une route legacy (`/auth/login`, `/auth/register`, `/auth/refresh`, `/chat/draft`) :
- [ ] Tous les clients (`GPOE26.Web`, `GPOE26.Windows`, scripts) sont basculés sur `/api/v1/*` ou `/bff/*`.
- [ ] La métrique OpenTelemetry `gpoe26.legacy.route.hits` (compteur `GPOE26.Migration`) est à **0 sur 2 releases consécutives**.
- [ ] Les tests E2E et `GPOE26.Evals` sont verts sans régression.
- [ ] Une sauvegarde PostgreSQL vérifiée précède le retrait.
