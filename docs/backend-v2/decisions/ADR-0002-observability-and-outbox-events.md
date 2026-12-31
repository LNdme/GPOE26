# ADR-0002 — Observabilité, corrélation et bus d'événements Outbox

- **Statut :** Accepté
- **Date :** 31 décembre 2026
- **Phase :** Phase 0 / Phase 1

## Contexte

`GPOE26.ServiceDefaults` configure déjà OpenTelemetry (traces, métriques ASP.NET/HTTP/Runtime, export OTLP) et les endpoints `/health` et `/alive`. En revanche, il n'existe aucun mécanisme fiable pour émettre des événements métier transactionnels (`user.logged_in.v1`, `model.usage.recorded.v1`, `agent.run.completed.v1`, etc.) garantissant zéro perte entre l'écriture métier et la publication.

## Décision

1. **Enveloppe d'événements versionnée (`ActivityEventEnvelope`)** dans `GPOE26.Activity` :
   - `EventId` (`Guid`, UUIDv7), `EventType` (suffixe `.v1`), `SchemaVersion`, `OccurredAt` (UTC), `Producer`, `UserId?`, `WorkspaceId?`, `AgentRunId?`, `TraceId?`, `PayloadJson`.
   - Règle absolue : **aucun contenu de prompt, réponse LLM, mot de passe, clé API ou secret** dans `PayloadJson`.
2. **Pattern Outbox transactionnel par service émetteur** :
   - Chaque service qui persiste des données écrit son événement dans une table Outbox (`activity_outbox_messages`) **dans la même transaction PostgreSQL** que son écriture métier.
   - Un dispatcher en arrière-plan (`OutboxDispatcher`) lit les messages en attente, publie vers les consommateurs enregistrés (`IActivityEventHandler`), applique un backoff exponentiel sur échec avec plafond de tentatives (`DeadLetteredAt`), et garantit l'idempotence côté consommateur via `EventId` (`activity_processed_events`).
3. **Corrélation & traces** :
   - Chaque événement capture `Activity.Current?.TraceId` (OpenTelemetry) afin de relier les requêtes HTTP, les écritures Outbox et les consommations asynchrones.
   - Les métriques métier (`gpoe26.activity.*`) et la redaction des données sensibles sont centralisées.

## Conséquences

- Zéro perte d'événement même si le processus crash immédiatement après le `COMMIT` SQL.
- Aucune dépendance à un broker externe (RabbitMQ/Kafka) pour la V2.
- Chaque consommateur doit être strictement idempotent sur `EventId`.
