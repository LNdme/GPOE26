# ADR-0009 — File de travaux PostgreSQL (SKIP LOCKED), leases et fencing

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 4

## Contexte

Les exécutions d'agents doivent survivre à la déconnexion du client, supporter plusieurs workers concurrents et reprendre après coupure d'un worker sans double exécution ni dépendance à RabbitMQ/Kafka.

## Décision

1. La file de travaux `IJobQueue` repose sur **PostgreSQL** dans le schéma `"agents"` (`agents.AgentRuns`).
2. Sur PostgreSQL, l'acquisition d'un travail utilise **`FOR UPDATE SKIP LOCKED`** combiné à un bail (`LeaseOwner`, `LeaseExpiresAt`) et un jeton monotone (`FencingToken`).
3. Le worker renouvelle son heartbeat périodiquement. Si un worker tombe en panne et laisse son bail expirer, un autre worker récupère le run via `ReclaimExpiredLeasesAsync` (incrémentation `Attempt` et `FencingToken`) ; toute écriture tardive de l'ancien worker portant un `FencingToken` obsolète est rejetée.
4. La soumission d'un run exige une clé d'idempotence `Idempotency-Key` (index unique `(UserId, IdempotencyKey)`).

## Conséquences

- Aucun broker externe à opérer pour la V2 ; capacité largement suffisante pour la cible (~20 runs simultanés).
- Remplacement ultérieur possible derrière `IJobQueue` sans impacter l'orchestrateur ni les API.
