# Load test (P11.2.2), December 2026

**Question:** does one production server (Hostinger KVM 2: 2 vCPU, 8 GB) handle three times the traffic expected
at launch?

**How:** a copy of production on one computer (`tests/load`): API, website, PostgreSQL and Caddy limited to two
CPUs with production's memory limits, PostgreSQL settings and Caddy configuration. The data was created through
the API: 200 published notes and past papers, 40 papers in the store, 2 plans, 1,000 learners with finished
profiles. k6 mixes visitors on the public site (35%), signed-in learners (50%), families paying (10%) and staff
(5%), each pausing between steps the way a person reads. Details are in `tests/load/README.md`.

**Assumed launch peak: 300 people online at once** (not documented anywhere; Phronesis to confirm). Three times
that is 900.

## Result

| Run | People | Failed requests | Pages, 95% within | API reads, 95% within | Sign-in, 95% within | Verdict |
| --- | ------ | --------------- | ----------------- | --------------------- | ------------------- | ------- |
| Before fixes | 900 | 69% | 60 s (timed out) | 60 s (timed out) | 32 s | Fails |
| Before fixes | 300 | 41% | 60 s (timed out) | 40 s | 30 s | Fails |
| After fixes 1–2 | 300 | 1.8%¹ | 0.16 s | 0.05 s | 0.49 s | **Passes** |
| After fixes 1–4 | 900 | 0.38% | 6.1 s | 3.4 s | 3.1 s | Stays up, too slow |

Targets: failed requests under 1%; 95% of pages within 1.5 s, API reads within 0.5 s, writes within 1 s,
sign-in within 1.5 s.
¹ All in the staff steps, from an expired staff token in the test script (fixed), not the server.

At 900 people the server answered about 84 requests a second with nothing crashing or running out of memory,
but both CPUs were full the whole time (API about 62%, website 76%, PostgreSQL 33%, Caddy 21% of one CPU
each), so requests queued. Peak memory: API 350 MB, website 227 MB, PostgreSQL 464 MB, Caddy 207 MB.

**Caveat:** the two CPUs the copy ran on are the two threads of one laptop core (Core Ultra 5 125H, inside
Docker Desktop's VM), which is probably weaker than a server's 2 vCPU. The numbers are a floor, not a forecast.

## What was found and fixed

1. **PostgreSQL planned every statement from scratch** and reset each connection between statements. With
   statements prepared automatically and no reset (`Max Auto Prepare=100;Auto Prepare Min Usages=2;No Reset On
   Close=true` in the connection string), `/auth/me` at 50 requests a second went from collapsing to 95% within
   35 ms, and the database's CPU for it fell from 60–90% to about 15%. Production and staging connection strings
   updated; `docs/runbooks/deploy.md` says how to ship a migration that drops or retypes a column.
2. **Website memory leak.** TanStack Query's clean-up time (5 minutes) also applied on the server, where each
   page render makes its own query client; every render left a 5-minute timer that held the whole request in
   memory (about 470 KB each). Under load the website ran out of memory and crashed. On the server the client
   now keeps no timer (TanStack's default there); memory stays flat at about 130 MB. Found with heap snapshots.
   Also: the website now gives up on the API after 5 seconds instead of holding a page, and asks which modules
   are released once per page.
3. **Caddy ran out of memory at 900 people** (128 MB; every encrypted connection costs memory) and was killed.
   Production limit raised to 512 MB; it peaked at 207 MB. The limits still add up to under 6 of the 8 GB.
4. **Library search** counted its filters with four more searches. Now one query counts all four.

PostgreSQL settings (`deploy/postgres/postgresql.conf`) needed no change: it was never the bottleneck after
fix 1, and used under 500 MB of its 2.5 GB.

## Decision for Phronesis

Launch traffic as assumed (300 at once) is handled with room to spare. Three times that keeps working but is
slow (pages in several seconds). Options, cheapest first:

- **Watch and upgrade when needed:** the uptime monitor and the server's CPU graph show it coming; moving to
  KVM 4 (4 vCPU, 16 GB) is a plan change at Hostinger, no code.
- **Cache the public pages** (home, prices, exam papers): today every visit renders the page because of the
  per-visit security nonce. Caching them would remove most of the website's CPU, at the cost of a different
  way of protecting scripts. Worth doing if marketing brings many visitors at once.
- **Start on KVM 4** if a launch campaign is expected to bring more than about 300 people at once.

Also to confirm: the expected peak (300 at once) itself.

## Not covered

The per-address rate limits were lifted (every virtual person came from one address); they are decision D4 of
the security review. Uploading files, live classes and the Staff Console's heavier reports were not in the mix.
