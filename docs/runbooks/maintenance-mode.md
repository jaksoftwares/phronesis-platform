# Maintenance mode

**Audience:** Super Admins, and whoever operates the server.
**What it does:** closes the platform to everyone but Super Admins while you work on it, and tells people why.

While it is on, every request from anyone else is answered with `503`, the code `platform.maintenance`, the message you
wrote and, if you gave one, when you expect to finish. These still answer: health checks, `GET /api/v1/maintenance`,
`GET /api/v1/features`, `GET /api/v1/organisation`, and signing in (so a signed-out Super Admin can get back in).

**It does not pause background work.** Emails, digests, reminders, invoice expiry and video processing carry on. To stop
those too, stop the API container instead.

## Close

The Staff Console screen arrives with P10.6. Until then, call the API with a Super Admin's access token:

```bash
curl -X PUT https://api.<domain>/api/v1/admin/maintenance \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"active":true,"message":"We are upgrading Phronesis. Please come back after 10 pm.","expectedEnd":"2027-01-10T19:00:00Z"}'
```

- The message is required (300 characters at most). Send the request again to change it.
- `expectedEnd` is optional and at most 7 days ahead. **It is only what people are told: the platform stays closed until
  you open it.**

## Open

Send the same request with `{"active":false}`, then check `GET /api/v1/maintenance` says `"active":false`. Every change is in
the audit trail as `admin.maintenance.set`.

## If nobody can open it

If no Super Admin can sign in, open it in the database and restart the API (or wait 30 seconds for its cache to expire):

```sql
UPDATE admin.maintenance_mode SET active = false, message = NULL, expected_end = NULL;
```

This skips the audit trail, so note who did it and why.
