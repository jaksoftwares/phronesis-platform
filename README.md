# Phronesis Platform

Backend for **Phronesis Homeschool**, a national online homeschool for Kenyan CBC learners (Grades 7–12), guardians, verified teachers, exam-paper buyers and Phronesis staff. Built with ASP.NET Core (.NET 10). The web client lives in the `phronesis-web` repository.

> **Rebuild in progress.** The platform is being rebuilt module by module following the [implementation plan](docs/plan/implementation-plan.md). The previous implementation is tagged `legacy-v0` and kept in [`legacy/`](legacy/) **for reference only**. It is not part of the build and is never deployed.

## Documentation

Start at [docs/README.md](docs/README.md): product, target architecture, plan, decisions, progress and ADRs.

## Run locally

Requires the .NET 10 SDK.

```bash
dotnet build Phronesis.slnx
dotnet run --project src/Phronesis.Api
curl http://localhost:5145/health/live   # → Healthy
```

The full local environment (PostgreSQL, Mailpit via Docker Compose), tests and CI arrive in Phase 1.

## Branches

`dev` → `test` → `main`. Work happens on local branches; the repository owner merges and pushes `dev`, `test` and `main`. `test` deploys to staging and `main` to production (decision D-019).

## Progress

```bash
node scripts/plan-progress.mjs        # regenerate docs/plan/PROGRESS.md
```
