# ADR-0012 — Politique de rétention, minimisation et protection des mineurs

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 0

## Contexte

GPOE26 accueille des apprenants (dont potentiellement des mineurs), des enseignants, des parents et des chercheurs. La V2 introduit des événements d'activité, des logs d'audit d'identité, des traces d'usage LLM et des artefacts d'agents : il faut fixer dès le socle les durées de rétention et les garanties de minimisation.

## Décision

1. **Minimisation stricte par défaut** :
   - **Aucun contenu de prompt, de réponse LLM, ni de document privé** n'est écrit dans `ActivityEvents`, `Outbox`, `AnalyticsDailyAggregates` ou les logs techniques.
   - Les identifiants directs (e-mail, nom complet) ne sont pas envoyés dans les prompts système ni dans les dimensions d'analytics.
2. **Durées de rétention cibles** :
   - Événements bruts (`ActivityEvents`) : **90 jours** (purge automatique planifiée).
   - Agrégats anonymisés (`AnalyticsDailyAggregates`, `LLMUsageDailyAggregates`) : **24 mois**.
   - Artefacts d'agents (`IObjectStorage` + `AgentRunArtifacts`) : **30 jours** (configurable par espace).
   - Logs techniques et tentatives de connexion (`LoginAttempts`) : **30 jours**.
   - Journal d'audit de sécurité (`IdentityAuditLog`) : conservation encadrée en ajout seul (12 mois par défaut, sans secrets).
   - Demandes d'export ou de suppression de compte (RGPD) : traitement complet sous **30 jours maximum** avec propagation aux modules V2.
3. **Mineurs** :
   - Aucun profilage publicitaire, aucune revente de données.
   - Respect des liens parent/enfant et opt-out de partage déjà présents (`ParentChildLink`, `SharingOptOut`).

## Conséquences

- Dès Phase 1, l'enveloppe d'événements `GPOE26.Activity` interdit explicitement les champs de contenu libre et applique une validation de taille/schéma.
- En Phase 5, un job de purge automatique appliquera ces fenêtres de rétention et sera couvert par tests automatisés.
