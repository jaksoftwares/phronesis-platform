# ZAP API scan, 17 December 2026

Active scan (`zap-api-scan.py`, ZAP 2.17.1) of every operation in `docs/api/openapi.v1.json`, against the release image behind the production Caddy settings, signed in as a Super Admin. The full HTML report (1.4 MB) is not kept in the repository.

| Risk | Alert | Instances |
|---|---|---|
| Low | Cross-Origin-Resource-Policy Header Missing or Invalid | 5 |
| Low | Private IP Disclosure | 1 |
| Low | Unexpected Content-Type was returned | 5 |
| Informational | A Client Error response code was returned by the server | 1363 |
| Informational | Authentication Request Identified | 2 |
| Informational | Information Disclosure - Sensitive Information in URL | 5 |
| Informational | Non-Storable Content | 5 |
| Informational | Re-examine Cache-control Directives | 5 |
