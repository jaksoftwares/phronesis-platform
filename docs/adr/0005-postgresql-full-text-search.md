# ADR 0005: PostgreSQL full-text search instead of OpenSearch at launch

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-012 |

## Context

Search covers resources, exam papers, subjects and topics. OpenSearch needs several GB of RAM, which the VPS cannot spare.

## Decision

Use PostgreSQL full-text search (weighted `tsvector`, `unaccent`) with `pg_trgm` for fuzzy matching, behind an `ISearchIndex` interface.

## Consequences

Good relevance for launch-scale catalogues with no extra system. If search load or features outgrow PostgreSQL, an OpenSearch projection can be added behind the same interface.
