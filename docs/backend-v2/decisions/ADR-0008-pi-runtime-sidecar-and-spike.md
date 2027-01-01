# ADR-0008 — Intégration du runtime Pi en sidecar isolé

- **Statut :** Accepté (spike encadré avant activation en production)
- **Date :** 31 décembre 2026
- **Phase :** Phase 4

## Contexte

L'analyse préliminaire [COMPARAISON_HARNESS_PI.md](../../../COMPARAISON_HARNESS_PI.md) a identifié `earendil-works/pi` (licence MIT, boucle d'agent TypeScript/Node avec mode RPC JSONL). Pi exécute ses extensions avec les droits du processus et demande explicitement son isolation en conteneur.

## Décision

1. `MafAgentRuntime` (`GPOE26.Agent.Runtime.Maf`) reste le **runtime de référence par défaut** en Phase 4.
2. Pi est modélisé comme un runtime externe (`AgentRuntimeKind.Pi`) exécuté uniquement en **processus/conteneur sidecar isolé** derrière le contrat `IAgentRuntime`, jamais embarqué dans les services ASP.NET Core.
3. Pi ne reçoit ni secrets GPOE26, ni claims d'autorisation, ni accès direct aux bases ; tous les outils métier passent par `IAgentToolExecutor` et les approbations humaines de `GPOE26.Agent.Execution`.
4. Un spike dédié (3–5 jours) valide la latence, le coût, le comportement RPC et le sandbox egress avant toute ouverture au-delà d'un profil pilote.

## Conséquences

- Zéro dépendance critique à Pi pour livrer l'exécution cloud persistante en Phase 4.
- L'architecture reste prête à brancher un adaptateur Pi isolé sans modifier les API de runs.
