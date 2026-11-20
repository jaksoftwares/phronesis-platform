# Backup and restore

**Targets (D-007, target architecture §3.3):** nightly backups, kept 7 daily, 4 weekly and 6 monthly; restore drill every month.
Recovery point: at most 24 hours of data lost. Recovery time objective: 4 hours (finalised in P11.2).

## What is backed up

| Data | How |
|---|---|
| Production database `phronesis_prod` | `pg_dump -Fc` through the PostgreSQL container |
| Private files (`phronesis-prod-files` volume): payment proofs, documents, exam-paper masters | File-level, deduplicated |

Both go to **encrypted, off-box object storage** using [restic](https://restic.net/) (S3-compatible, e.g. Backblaze B2 or Cloudflare R2). The restic password is the only way to read the backups. Keep it in the owner's password manager **and** one other safe place. Without it the backups are useless.

Staging is not backed up. Its data is disposable demo data.

## Schedule

`phronesis-backup.timer` runs [`deploy/scripts/backup.sh`](../../deploy/scripts/backup.sh) at 02:30 Nairobi time (23:30 UTC). Every Sunday it also verifies a 5% sample of stored data (`restic check`).

If `BACKUP_ALERT_URL` is set (for example an uptime-monitor heartbeat URL), the script pings it on success and posts to `…/fail` on failure. A missing ping is itself an alert.

```bash
systemctl list-timers phronesis-backup.timer     # next run
journalctl -u phronesis-backup.service -n 50     # last run's output
```

## Restore

```bash
cd /srv/phronesis/deploy
docker run --rm --env-file backup.env restic/restic:0.18.0 snapshots    # list snapshots
scripts/restore.sh latest staging          # drill: production backup → staging
scripts/restore.sh <snapshot-id> production # real recovery (asks you to type "production")
```

The restore loads the database into a temporary database first, then swaps it in. It replaces the files volume, runs `migrate` and starts the API and web again.

## Monthly restore drill

1. `scripts/restore.sh latest staging`
2. Check the following on staging:
   - `/health/ready` is healthy.
   - You can sign in as a staff account.
   - A recent payment proof opens.
   - The latest records (e.g. yesterday's payments) are present.
3. Reseed staging (`docker compose … run --rm api migrate && … run --rm api seed`) or restore the previous staging state, so production personal data does not stay on staging.
4. Add a row to the drill log below.

### Drill log

| Date | Snapshot | Restored to | Duration | Checks passed | By |
|---|---|---|---|---|---|
| | | | | | |
