# Architecture Decision Records

Each record explains one significant architectural choice: context, decision and consequences. Records are immutable; a changed decision gets a new record that supersedes the old one.

| ADR | Title | Status |
|---|---|---|
| [0001](0001-postgresql-system-of-record.md) | PostgreSQL as the system of record | Accepted |
| [0002](0002-modular-monolith-module-by-module-rebuild.md) | Modular monolith, rebuilt module by module | Accepted |
| [0003](0003-single-vps-lean-infrastructure.md) | Single Hostinger KVM 2 VPS with lean infrastructure | Accepted |
| [0004](0004-no-commercial-mediator-or-mapper.md) | No commercially licensed mediator or mapper | Accepted |
| [0005](0005-postgresql-full-text-search.md) | PostgreSQL full-text search instead of OpenSearch at launch | Accepted |
| [0006](0006-hangfire-and-transactional-outbox.md) | Hangfire and a transactional outbox for background work | Accepted |
| [0007](0007-token-and-session-design.md) | Token and session design | Accepted |
| [0008](0008-release-discipline-and-feature-flags.md) | Release discipline: only finished work in the app | Accepted |
