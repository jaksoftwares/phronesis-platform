# ADR 0006: Hangfire and a transactional outbox for background work

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-013 |

## Context

Notifications, reminders, expiry jobs and projections must happen reliably after a transaction commits. RabbitMQ is not affordable on the VPS at launch.

## Decision

Domain events are written to an outbox table in the same transaction as the business change. A Hangfire job on PostgreSQL storage dispatches them and runs scheduled jobs. Hangfire runs inside the API process initially.

## Consequences

Exactly-once-after-commit behaviour without a broker. A broker can be added later by changing the dispatcher.
