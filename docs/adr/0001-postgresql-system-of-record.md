# ADR 0001: PostgreSQL as the system of record

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-001 |

## Context

The legacy code used SQL Server LocalDB, while every specification (foundation, database, API) assumes PostgreSQL. No production data exists yet.

## Decision

Use PostgreSQL 17 as the only system of record, accessed through EF Core with Npgsql. One database, one schema per module, snake_case naming, UUID v7 keys, `timestamptz`, `numeric(19,4)` money. Legacy SQL Server migrations are archived and a new migration baseline is created.

## Consequences

Aligns code with the specs and the hosting plan (open-source, runs on the VPS). The switch is cheapest before any data exists. Legacy migrations cannot be reused.
