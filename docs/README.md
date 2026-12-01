# Phronesis Platform Documentation

Phronesis is a national online homeschool platform for Kenyan CBC learners, guardians, verified teachers, exam-paper buyers and Phronesis staff. This folder is the **single source of truth** for product, architecture, plans and decisions for both repositories (`phronesis-platform` and `phronesis-web`).

## Source of truth

| Question | Authoritative document |
|---|---|
| What problem are we solving and for whom? | [product/problem-definition-and-discovery.md](product/problem-definition-and-discovery.md) |
| Which modules make up the platform? | [product/system-modules.md](product/system-modules.md) (blueprint, M00–M36) + M37 Exam Papers Store in the [decision log](plan/decisions-and-business-rules.md) |
| What system are we building and how does it run? | [plan/target-architecture.md](plan/target-architecture.md) |
| In what order do we build it, and what is "done"? | [plan/implementation-plan.md](plan/implementation-plan.md) |
| How far along are we? | [plan/PROGRESS.md](plan/PROGRESS.md) (generated), weekly reports in [plan/status/](plan/status/), exit reviews in [plan/reviews/](plan/reviews/) — process in [plan/progress-tracking.md](plan/progress-tracking.md) |
| What has been decided, and what is still open? | [plan/decisions-and-business-rules.md](plan/decisions-and-business-rules.md) |
| Why was an architectural choice made? | [adr/](adr/) |
| Database design | [specs/database-architecture-specification.md](specs/database-architecture-specification.md) |
| API surface | [specs/api-endpoint-specification.md](specs/api-endpoint-specification.md); the built contract is the generated OpenAPI document |
| Backend foundation principles | [specs/backend-foundation-specification.md](specs/backend-foundation-specification.md) |
| Where we started from | [audit/2026-11-20-platform-audit.md](audit/2026-11-20-platform-audit.md) |
| How to operate the platform | [runbooks/](runbooks/) |
| Brand and design system | `phronesis-web/docs/design-system/brand-and-design-system.md` |

When documents disagree, the order of precedence is: decision log → implementation plan → target architecture → specs → product documents. Fix the lower document when you notice a conflict.

## Folders

| Folder | Contents |
|---|---|
| `product/` | Problem definition and module blueprint (business intent) |
| `specs/` | Database, API and foundation specifications; module specs (`specs/modules/`), permission matrix and data inventory as they are written |
| `plan/` | Implementation plan, target architecture, decisions, progress |
| `adr/` | Architecture decision records |
| `audit/` | Dated audits and reviews |
| `runbooks/` | Operational procedures |
| `curriculum/` | Curriculum datasets for import, with their sources and how they were made (`kicd-2024/`: Grades 7–10 from KICD's designs) |
| `archive/` | Superseded documents, kept for history only |

## Conventions

- File names: lowercase, hyphenated, `.md`. Dated documents start with `YYYY-MM-DD` (or `YYYY-MM`).
- A superseded document moves to `archive/` with a banner naming its replacement; it is never silently edited to mean something else.
- New decisions go in the decision log first; architecturally significant ones also get an ADR.
