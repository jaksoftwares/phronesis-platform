# ADR 0003: Single Hostinger KVM 2 VPS with lean infrastructure

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-007 |

## Context

Production runs on one Hostinger KVM 2 (2 shared vCPU, 8 GB RAM, 100 GB NVMe). The foundation spec listed Redis, RabbitMQ, Hangfire, MinIO and OpenSearch.

## Decision

Run Caddy, the Next.js web app, the API (with Hangfire inside it) and PostgreSQL in Docker Compose on the VPS, with a small staging stack beside production. Files go to a private disk volume behind an `IFileStorage` abstraction. Logs, traces, error tracking and uptime monitoring are hosted off-box. Backups are encrypted and stored off-box. OpenSearch, RabbitMQ and Redis are deferred until measured need.

## Consequences

Fits the memory budget with headroom; fewer systems to operate. Scale-up path: move PostgreSQL to its own server, upgrade the VPS, separate the worker.
