# ADR 0008: Release discipline: only finished work in the app

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | D-018 |

## Context

The legacy app shipped mock data, heading-only pages and 227 endpoints returning 501.

## Decision

The product exposes only complete workflows. Unreleased modules are switched off by server-side feature flags (routes 404, no navigation). CI fails on placeholder copy, mock data outside tests, 501 endpoints, mock providers outside development and dev-only routes. Delivery progress is tracked internally, never in the app.

## Consequences

Users only ever see a professional, working product. Work can be merged early behind flags without being exposed.
