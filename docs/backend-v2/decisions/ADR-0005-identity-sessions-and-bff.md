# ADR-0005 — Modèle d'identité unifié, sessions et BFF Web

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 2

## Contexte

Le service `User` repose sur `AppUser` (`Id` Guid, `Email?`, `Username`, `PasswordHash` BCrypt), des JWT signés HMAC-SHA256 et un renouvellement `/auth/refresh` sans stockage serveur de session. Le client `GPOE26.Web` (Blazor Interactive Server) stocke le jeton chiffré dans `ProtectedLocalStorage`, et `GPOE26.Windows` est un client natif WinUI 3.

## Décision

1. **Racine d'identité conservée** : `AppUser.Id` (`Guid`) reste l'identifiant canonique GPOE26. `AppUser.PasswordHash` devient nullable pour autoriser les comptes 100 % OAuth (Google / GitHub) sans duplication de table utilisateurs. `AccountTokens` (vérification d'e-mail, mot de passe oublié) est réutilisé.
2. **Schéma dédié `"identity"` dans `userdb`** :
   - `ExternalIdentities` (unique `(Provider, ProviderUserId)`) — jamais de fusion automatique par adresse e-mail.
   - `UserSessions` (révocables côté serveur) & `RefreshTokens` (jetons opaques hachés SHA-256, rotation systématique et **révocation complète de la session en cas de détection de réutilisation**).
   - `OAuthStates` (usage unique côté serveur, PKCE S256 + `state` + `nonce`, liste blanche d'URI de retour).
   - `LoginAttempts` (verrouillage progressif) & `IdentityAuditLog` (ajout seul).
3. **Sessions clientes** :
   - **Web (`GPOE26.Web`)** : endpoints BFF HTTP dédiés (`/bff/login`, `/bff/refresh`, `/bff/logout`, `/bff/session`, `/bff/csrf`) hors circuit SignalR, cookie chiffré DataProtection `HttpOnly; SameSite=Lax` (`Secure` hors dev) + en-tête anti-CSRF `X-CSRF-Token`.
   - **Desktop (`GPOE26.Windows`) / API** : OAuth 2.1 PKCE via navigateur système + JWT d'accès court (≤ 15 min) + refresh token opaque tournant (≤ 30 j).
4. **Liaison / dissociation** : session récente obligatoire (`auth_time` < 5 min), impossibilité de dissocier le dernier moyen de connexion.

## Conséquences

- Les comptes existants (y compris élèves sans e-mail avec code personnel) continuent de fonctionner sans réinitialisation.
- La compromission d'un refresh token est détectée et coupe immédiatement la session associée.
