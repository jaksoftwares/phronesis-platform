# ADR 0002: Modular monolith, rebuilt module by module

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-002 |

## Context

The legacy backend had business logic in controllers, duplicated controllers for the same capability and no enforced boundaries. Patching it would keep those patterns.

## Decision

Keep one deployable ASP.NET Core application with four layers (Api, Application, Domain, Infrastructure) organised by module inside each layer. Module boundaries are enforced by architecture tests. Each module is rebuilt as a complete vertical slice from its specification; legacy code is kept in `legacy/` for reference only and deleted as each module is replaced.

## Consequences

Clear ownership per module and a path to extract services later. Rebuilding takes longer than patching but avoids carrying known defects.
