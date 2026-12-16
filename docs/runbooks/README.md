# Runbooks

Step-by-step operational procedures. Each runbook is written when the capability it describes is built (see the implementation plan), and is tested before it is relied on.

| Runbook | Status |
|---|---|
| [Local development setup](local-setup.md) | Written in Phase 1; verified on a developer machine |
| [Deploy, rollback and first-time server setup](deploy.md) | Written in Phase 1; first run when the VPS is provisioned (P1.5.4) |
| [Backup and restore, with drill log](backup-restore.md) | Written in Phase 1; first drill after the first production backup (P1.5.5) |
| [Secrets rotation](secrets-rotation.md) | Written in Phase 1 |
| [Maintenance mode](maintenance-mode.md) | Written in Phase 10 (P10.1); try it on staging before it is needed |
| [Security incident](security-incident.md) | Written in Phase 10 (P10.5); the legal adviser confirms who must be told, and a practice run is due, before launch |
| Disaster recovery (RPO 24 h / RTO 4 h) | Phase 11 (P11.2) |
| Staff guides: payment confirmation, reviews, support, safeguarding | Phase 11 (P11.3) |
