# ADR-0006 — Chiffrement BYOK par enveloppe, quotas et séparation des financements

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 3

## Contexte

La V2 supporte simultanément les appels financés par la plateforme (`PlatformFunded`) et les clés API personnelles des utilisateurs (`UserFunded` / BYOK). Toute fuite de clé ou confusion entre budgets présente un risque critique de sécurité et de coût.

## Décision

1. **Chiffrement par enveloppe AES-256-GCM** :
   - Chaque clé BYOK est chiffrée avec une clé de données (DEK) AES-256 aléatoire unique.
   - La DEK est elle-même chiffrée (enveloppée) par une clé maître identifiée par `KeyVersion`, fournie exclusivement hors base (variables d'environnement / secret manager).
   - La rotation de la clé maître se fait par ré-enveloppement (`RewrapDek`) sans exposer ni réécrire le texte clair utilisateur.
   - Après enregistrement, l'API ne renvoie jamais la clé en clair : uniquement son masque `…last4`.
2. **Périmètre BYOK MVP** : niveau utilisateur (`UserProviderCredentials`). L'extension au niveau espace (`WorkspaceProviderCredentials`) reste optionnelle pour une itération ultérieure.
3. **Séparation stricte et quotas** :
   - Chaque requête enregistre explicitement `FundingSource` (`PlatformFunded` ou `UserFunded`).
   - **Invariant non négociable** : une clé BYOK absente, révoquée ou invalide **échoue explicitement (`byok_credential_invalid`)** et ne consomme **jamais** silencieusement le budget `PlatformFunded`.
   - Les quotas plateforme appliquent un avertissement à **80 %** et un arrêt net à **100 %** (HTTP 429).

## Conséquences

- Les tests automatisés de non-fuite vérifient que la clé brute n'apparaît ni dans les réponses, ni dans les exceptions, ni dans les événements Outbox.
