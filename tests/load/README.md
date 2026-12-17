# Load test

Checks that one production server (Hostinger KVM 2: 2 vCPU, 8 GB) handles three times the traffic expected
at launch. It runs a copy of production on one computer: the API, website, PostgreSQL and Caddy share two CPUs
and have production's memory limits, PostgreSQL settings and Caddy configuration. k6 runs on other CPUs.

Results are in `docs/plan/reviews/phase-11-load-test.md`.

## What it does

`setup.mjs` creates the data through the API, the way staff and families would: a Super Admin and an academic
reviewer (both with two-step verification), 160 notes and 40 past papers that go through review and are
published, a store product for each paper, two plans, and 1,000 learners who confirm their email and finish
their profile.

`journeys.js` (k6) mixes four kinds of people. Each waits between steps the way a person reads a page:

| Share | Who | What they do |
| ----- | --- | ------------ |
| 35% | Visitors | Home, exam papers, one paper, subjects, prices (pages drawn by the website) |
| 50% | Learners | Sign in once, then home, assigned work, classes, the library, a search, a resource (30% open the document), progress |
| 10% | Families paying | See the plans, place an order, report the M-PESA payment |
| 5% | Staff | The payments queue, orders, the dashboard |

## Targets

Expected launch peak (assumed, to be confirmed by Phronesis): **300 people online at once**. The test runs
three times that, **900**, ramping up for 3 minutes and holding for 5 (`HOLD` changes it).

| Measure | Pass mark |
| ------- | --------- |
| Failed requests | under 1% |
| Pages (95th percentile) | under 1.5 s |
| API reads (95th percentile) | under 500 ms |
| API writes (95th percentile) | under 1 s |
| Sign-in (95th percentile) | under 1.5 s (password hashing is slow on purpose) |

## Running it

Needs Docker and images of the API and website built from the code under test (`docker build` in each repo).

```bash
cd tests/load
node prepare.mjs                                   # .work/: fresh keys, Caddyfile with local certificates
export API_IMAGE=phronesis-api:load WEB_IMAGE=phronesis-web:load
docker compose up -d postgres mail
docker compose run --rm api migrate && docker compose run --rm api seed
cat .work/admin-password | docker compose run --rm -T api create-super-admin load-admin@phronesis.test "Load Admin"
docker compose up -d
docker run --rm --network phronesis-load --cpuset-cpus 4-9 -v "$PWD/.work:/work" -v "$PWD/setup.mjs:/setup.mjs:ro" \
  node:24-alpine node /setup.mjs
docker run --rm --network phronesis-load --cpuset-cpus 4-11 -v "$PWD/.work:/work" -v "$PWD/journeys.js:/journeys.js:ro" \
  grafana/k6:2.3.0 run --summary-export /work/summary.json /journeys.js   # PEAK=900 HOLD=5m by default
docker compose down -v                              # afterwards
```

Use `-e PEAK=...` to try other sizes. Keep the computer awake for the whole run: if it sleeps, the run is not valid. Every virtual person comes from one address, so `prepare.mjs` lifts the
per-address rate limits; those limits are a separate question (security review, decision D4).
On Docker Desktop for Windows, prefix the `docker run` lines with `MSYS_NO_PATHCONV=1` and use `$(pwd -W)`.
