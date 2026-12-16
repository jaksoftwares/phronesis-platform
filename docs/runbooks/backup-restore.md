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

### Accounts deleted since the backup

A restore brings back accounts that people had deleted after the backup was made. They must be deleted again.

1. **Before restoring**, if the current database can still be read, list them and keep the list off the server:

   ```sql
   SELECT user_id FROM compliance.data_requests WHERE kind = 'Deletion' AND erased_at > '<time of the backup>';
   ```

2. **After restoring**, queue each one again. The platform deletes them within a few minutes:

   ```sql
   DELETE FROM compliance.data_requests WHERE user_id = '<id>' AND kind = 'Deletion' AND status IN ('Requested', 'Queued', 'Running');
   INSERT INTO compliance.data_requests (id, user_id, requested_by, kind, status, requested_at, attempts, files_to_delete, created_at, updated_at)
   VALUES (gen_random_uuid(), '<id>', '<id>', 'Deletion', 'Queued', now(), 0, '[]', now(), now());
   ```

3. Check that each is `Completed`. One that went back to `Requested` says why in `problem`, and is decided in the Staff Console.

If the current database can't be read, the list is lost with it: compare the "account has been deleted" emails in the mail
provider's log with the restored accounts.

Until a backup is thrown away (at most 6 months), it still holds the details of people deleted since. Backups are encrypted
and only used to recover.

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
