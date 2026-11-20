# ADR 0004: No commercially licensed mediator or mapper

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-011 |

## Context

MediatR and AutoMapper moved to commercial licences in 2025.

## Decision

Use thin in-house `ICommandHandler`/`IQueryHandler` abstractions with decorators (validation, transaction, audit, logging) registered via Scrutor, and explicit mapping (or Mapperly, source-generated).

## Consequences

No licence cost or compliance risk; slightly more code we own, but it stays simple and explicit.
