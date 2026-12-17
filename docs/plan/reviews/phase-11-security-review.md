# Security review (P11.2.1)

<!-- The review asked for by P11.2.1: OWASP ASVS 5.0 Level 2, an OWASP ZAP scan, and every high or medium
     finding fixed. Repeat it before go-live if anything here changes, and once a year after. -->

| Item | Value |
|---|---|
| Done | 2026-12-17 |
| Code reviewed | `p11/hardening` in both repositories (branched from `dev` at `f46aae2` / `8ff170e`) |
| Standard | OWASP ASVS 5.0.0, Level 2: all 253 Level 1 and 2 requirements. The list was read from OWASP's published file for 5.0.0. |
| Scanned | A throwaway copy of production on one computer: the release images of the API and website, PostgreSQL, and Caddy with the production `Caddyfile` (local certificates). Every module turned on. |
| Tools | OWASP ZAP (stable image): a baseline scan of the website, and an active scan of every API endpoint from the OpenAPI contract, signed in as a Super Admin. gitleaks 8.21 over the full history of both repositories. Trivy 0.75 on the API Dockerfile. `npm audit` and `dotnet list package --vulnerable`. |
| Not covered | Staging and the real server (not built yet): TLS settings on the real domain, the firewall, SSH, backups. These are checked when the server exists (P1.5.4). |

## Result

**ZAP found nothing high, and nothing medium except one setting kept on purpose (D6).**

| Scan | High | Medium | Low | Notes |
|---|---|---|---|---|
| API, active, every endpoint in the contract (547 requests and their variants), signed in as a Super Admin | 0 | 0 | 3 | No server errors. The lows are expected: the device list shows a person their own sign-in address; CSV downloads are CSV; the API's cross-origin resource policy is `same-site`, not `same-origin` (the website is a sibling site). |
| Website, baseline (crawl and check every answer), after the fixes below | 0 | 1 | 1 | Medium: the page policy allows inline styles (D6). Low: no `Cross-Origin-Embedder-Policy`, which would stop lesson videos playing in Bunny's player. One informational note (the sort order appears in the page's own address tags) was checked by hand: hostile input comes back escaped. |

The first website baseline also found that the page policy didn't name `worker-src` (medium), and that scripts, styles and fonts were served without `nosniff` and a permissions policy (low). Both fixed: the policy names `worker-src 'self'`, and Caddy adds both headers to every answer. Reports: [zap-2026-12/](zap-2026-12/).

Before this review there were **two high** and **three medium** findings. All are fixed, with tests:

| # | Finding | Severity | Fixed by |
|---|---|---|---|
| 1 | **Anyone could make the site's modules disappear.** Every page in a module asks the API whether that module is released, and pages ask the API for their content. Those calls come from the web server, so the API counted them all against one address: 300 a minute for every visitor together. Ordinary busy traffic, or one person refreshing, would turn every module page into "page not found" for everybody. | High (availability) | The web server now calls the API inside the server's private network and passes on each visitor's own address (as the proxy recorded it, so a visitor can't make one up). Each visitor has their own allowance again. `API_INTERNAL_ORIGIN` in both compose files. |
| 2 | **Two-step codes could be guessed without limit.** A correct password cleared the count of wrong attempts, including wrong two-step codes. Someone who knew a password could try four codes, sign in again, try four more, and never be locked out. | High | The count is cleared only once the second step passes. Test: `Entering_the_password_again_does_not_clear_wrong_codes`. |
| 3 | Setting up two-step verification didn't ask for the password. Someone who found a device left signed in could add their own authenticator app; for a staff account that also switches on staff access for that session (ASVS 7.5.1). | Medium | The password is asked for again first; wrong ones count towards the lockout. Account settings ask for it before showing the QR code. |
| 4 | Passwords were hashed with 100,000 rounds of PBKDF2-SHA512, the framework default, below OWASP's 210,000 (ASVS 11.4.2). | Medium | 210,000 rounds. Existing hashes are upgraded the next time each person signs in. |
| 5 | One-time tokens in email links (`?token=…`) and file links were written to the web server's access log (ASVS 14.2.1). | Medium | Caddy's log replaces them with `REDACTED`; the `Referer` header is not logged. Checked by sending requests to Caddy with these settings. |

Low findings, also fixed:
- A page number far past the end (`page=2147483647`) and text with a zero byte caused server errors (500). Both now get a proper answer. Test: `Odd_requests_are_answered_not_errors`.
- A curriculum spreadsheet is a zip file, so a small upload could unpack to gigabytes in memory (ASVS 5.2.3). Spreadsheets that unpack to more than 100 MB or 1,000 parts are refused before they are opened. Only staff with `curriculum.manage` can upload one.
- API answers had no `Cache-Control` unless the endpoint set one, so a browser or proxy could keep a copy of private data (ASVS 14.3.2). Now `no-store` unless the endpoint says otherwise.
- The request log said what was refused but not who asked (ASVS 16.3.2). It now records the account ID (never a name or address).
- Passwords made only of the school's own words ("Phronesis2026!", "homeschool kenya") were allowed (ASVS 6.2.11). They are refused; the words inside a longer phrase are fine.

Found along the way, not security issues:
- **Under heavy load, module pages say "page not found".** The website gives up asking the API whether a module is released after 3 seconds and hides the page to be safe. Seen while the API scan was running. For the load test (P11.2.2) to measure.
- **The website's release image could not be built.** Its `package-lock.json` lacked two packages that only Linux installs use, and the newer npm in the image refuses that. Regenerated with the image's npm; no version changed.

## Decisions for Phronesis

These are not fixed, because each is a choice with a cost. They are listed so someone decides.

| # | Point | ASVS | Recommendation |
|---|---|---|---|
| D1 | **Uploaded files are not virus-scanned.** Uploads are limited by type, checked by their first bytes, stored under names the server makes up, never run, and served as downloads with a sandbox policy. But a PDF or Word file with a known virus would be passed on to whoever opens it. | 5.4.3 | Add ClamAV before parents and teachers upload at scale. It needs about 1 GB of memory, an eighth of the server. Until then, staff should treat uploads from unknown people with care. |
| D2 | **A locked account says it is locked.** After five wrong passwords the message changes, so someone could tell that an email address has an account. (Registration and password reset don't reveal it.) | 6.3.8 (Level 3) | Keep: telling a real person to wait 15 minutes matters more to a parent than hiding this, and it isn't a Level 2 requirement. |
| D3 | **Ending other sessions doesn't ask for the password again.** | 7.5.2 | Keep: ending sessions only ever protects the account. |
| D4 | **Per-address limits and shared connections.** Many Kenyan mobile users share one public address, and a school's computers usually do too. The limits are 10 sign-ins a minute and 300 requests a minute per address. | 2.4.1 | Measure in the load test (P11.2.2) and raise them if real use needs it. They are settings (`RateLimits`), not code. |
| D5 | **Inside the server, traffic between containers is not encrypted** (web server to API, API to PostgreSQL). Everything runs on one machine, on private Docker networks; the database network has no outside access. | 12.3.1, 12.3.3 | Keep while everything is on one server. Encrypt if any part moves to another machine. |
| D6 | **The website's Content Security Policy allows inline styles** (`style-src 'unsafe-inline'`; ZAP rates this medium). The menus, pop-ups and toasts position themselves with inline `style` attributes. Scripts are strictly limited (a one-off nonce), which is what stops cross-site scripting; inline styles can change how a page looks but can't run code. | 3.4.3 | Tighten to `style-src 'self' 'nonce-…'` plus `style-src-attr 'unsafe-inline'` (style attributes only, no injected style sheets). That needs a browser run over every page to find anything it breaks. |

## ASVS 5.0 Level 2, chapter by chapter

"Not used" means the platform has no such feature (for example GraphQL, WebSockets, OAuth, LDAP, SAML, WebRTC), so the requirement doesn't apply.

| Chapter | Result | Notes |
|---|---|---|
| V1 Encoding and sanitisation | Met | Data goes to PostgreSQL through EF Core or `SqlQueryRaw` with parameters only; the few SQL strings built in code take only fixed names, never input. No shell commands, no XML parsing of uploads (the spreadsheet library reads Office files), no templates built from input, no `eval`. React escapes all text; the one `dangerouslySetInnerHTML` (search-engine data) escapes `<`. CSV exports prefix formula characters. Email text is plain; addresses are validated. The only outgoing requests go to fixed addresses (Bunny, Have I Been Pwned), so there is nothing to forge. Meet links are rebuilt from a strict pattern, never passed through. |
| V2 Validation and business logic | Met | Every command has a validator at the API; the browser's checks are only for convenience. Limits (page sizes, uploads, rows, booking rules, download counts) are in the domain code and its tests. Each command runs in one transaction. A class time can be held by only one active booking (a unique database index), and orders and payments use optimistic concurrency, so two people acting at once can't both succeed. Rate limits on sign-in, payments, uploads, search and file links. |
| V3 Web front end | Met | Cookie `__Secure-` prefixed, `HttpOnly`, `Secure`, `SameSite=Lax`, limited to `/api/v1/auth`. The website sends a nonce-based Content Security Policy with `frame-ancestors 'none'`; the API sends `default-src 'none'`. `nosniff`, a referrer policy and HSTS (one year) everywhere. CORS lists the exact web address; the two cookie endpoints also check `Origin`. Files are served as downloads with `Content-Security-Policy: sandbox`. Website and API are on separate hostnames. No `postMessage`, no plug-ins. The `__Host-` prefix (3.3.3) isn't possible because the cookie is limited to a path; `__Secure-` with a path is the stated alternative. |
| V4 Web services | Met | Every response has the right `Content-Type`. Forwarded headers are believed only from the proxy's network. GraphQL and WebSockets: not used. |
| V5 Files | Met, except D1 | Each upload names a policy (types, first bytes, size). Stored names are made by the server; the person's file name is kept only as a label and cleaned. Zip-based uploads are size-checked (fixed above). Downloads set `Content-Disposition`. |
| V6 Authentication | Met | 12 to 128 characters, no composition rules, paste allowed, checked against breached passwords and the school's own words. Lockout after 5 wrong passwords or codes (fixed above). Two-step verification by authenticator app, required for staff; codes used once, recovery codes hashed and generated by the system's secure random source. Reset links last one hour, are used once, and don't bypass two-step verification. No default accounts: the first Super Admin is created by a command, with the password on standard input. No security questions. |
| V7 Sessions | Met, D3 | Access tokens last 10 minutes; the session ends after 7 days unused and 30 days at most (ADR 0007). The refresh token is replaced on every use and reuse ends the session. Signing out, suspension, password changes and staff action end sessions at once. People see their devices and can end them; staff can end someone's sessions. Changing the email address, the password and (now) setting up two-step verification ask for the password. |
| V8 Authorisation | Met | Every endpoint is in the authorisation matrix test (who may call it, and that everyone else gets 401 or 403). Each handler that takes an ID was read for this review: records belong to the caller, or the caller holds a staff permission for them; otherwise the answer is "not found". Learners' data is limited to their guardians and assigned teachers. |
| V9 Tokens | Met | HS256 only, issuer, audience and lifetime checked, and the session must still be active. File links are signed with a separate key derived from the token key. |
| V10 OAuth and OIDC | Not used | |
| V11 Cryptography | Met | PBKDF2-SHA512 at 210,000 rounds (fixed above). AES-256-GCM for authenticator secrets, with a version prefix so the key can be changed. HMAC-SHA256 for tokens and links. Random values from the system's secure generator. SHA-1 appears only where a standard requires it (authenticator codes, the breached-password lookup), never to protect anything. Keys and how to change them: `docs/runbooks/secrets-rotation.md`. |
| V12 Secure communication | Met, D5 | Caddy serves TLS 1.2 and 1.3 only, with automatic public certificates and HTTP/3. Outgoing calls use HTTPS with certificate checks. |
| V13 Configuration | Met | The API refuses to start in Staging or Production with unsafe settings (no HTTPS origins, no trusted proxy, docs exposed in Production, sensitive data logging). Secrets come from environment files outside the repository (mode 600); none are in git (gitleaks: only test keys). Images run as non-root, read-only, with no new privileges; the API image has no shell. Each environment has its own database user that is not a superuser. No source control files, directory listings or debug pages in the images; the API reference is off in Production; the jobs dashboard needs `admin.jobs`. |
| V14 Data protection | Met | Personal data is listed in `docs/specs/data-inventory.md` with how long it is kept. Tokens never travel in a query string except one-time email links, now kept out of logs. The access token lives only in memory. Browser storage holds only the theme choice and unsent answers in an assessment. Private answers say `no-store` (fixed above). No trackers. |
| V15 Secure coding | Met | No known vulnerable packages (`npm audit`: 0; NuGet: 0); both checks run in CI and fail the run. Requests are bound to typed records, so extra fields are ignored (no mass assignment). Long work (reports, data copies, emails) runs in background jobs. Proposed rule for Phronesis to adopt (ASVS 15.1.1): fix a known vulnerability in a package within 7 days if it is high or critical, 30 days otherwise. |
| V16 Logging | Met | One JSON line per request (method, route, status, time, account ID), never bodies, query strings or tokens; properties with sensitive names are removed. Sign-ins, failures, lockouts, two-step events, password and email changes and role changes are recorded as security events with time, address and device, and shown to staff. Staff actions go to the audit trail. Errors give a generic message with a reference ID. Logs from the server go to the error tracker when one is configured (P1.5.6). |
| V17 WebRTC | Not used | Live classes use Google Meet. |

## Checks run

| Check | Result |
|---|---|
| API tests touched by the fixes (two-step, sign-in, passwords, edge security, curriculum import, library search, request pipeline) | 73 passed |
| Application tests (password policy) | 18 passed |
| Full API test suite | 7,211 passed, 0 failed (all five test projects) |
| Website: type check, lint, unit tests, hygiene | 400 tests passed; type check, lint and hygiene clean |
| `npm audit`, `dotnet list package --vulnerable` | No vulnerabilities |
| gitleaks, full history of both repositories | 2 hits, both fake keys inside tests |
| Trivy on the API Dockerfile | No misconfigurations |
| ZAP | See Result |
