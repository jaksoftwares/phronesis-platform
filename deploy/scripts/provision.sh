#!/usr/bin/env bash
# First-time setup of the Hostinger KVM 2 (Ubuntu 24.04 LTS). Run once as root over SSH:
#   scp -r deploy root@<vps>:/root/phronesis-deploy && ssh root@<vps> bash /root/phronesis-deploy/scripts/provision.sh <admin-user> "<ssh-public-key>"
# Idempotent: safe to re-run. Afterwards log in only as <admin-user> with the SSH key.
set -euo pipefail

admin_user="${1:?admin user name}"
ssh_key="${2:?SSH public key for the admin user}"
root=/srv/phronesis

echo "== Packages and automatic security updates"
export DEBIAN_FRONTEND=noninteractive
apt-get update -q
apt-get install -yq ca-certificates curl ufw fail2ban unattended-upgrades
dpkg-reconfigure -f noninteractive unattended-upgrades

echo "== Admin user with SSH key only"
id "$admin_user" >/dev/null 2>&1 || adduser --disabled-password --gecos "" "$admin_user"
usermod -aG sudo "$admin_user"
install -d -m 700 -o "$admin_user" -g "$admin_user" "/home/$admin_user/.ssh"
grep -qxF "$ssh_key" "/home/$admin_user/.ssh/authorized_keys" 2>/dev/null || echo "$ssh_key" >> "/home/$admin_user/.ssh/authorized_keys"
chown "$admin_user:$admin_user" "/home/$admin_user/.ssh/authorized_keys"
chmod 600 "/home/$admin_user/.ssh/authorized_keys"
echo "$admin_user ALL=(ALL) NOPASSWD:ALL" > "/etc/sudoers.d/90-$admin_user"
chmod 440 "/etc/sudoers.d/90-$admin_user"

cat > /etc/ssh/sshd_config.d/90-phronesis.conf <<'EOF'
PermitRootLogin no
PasswordAuthentication no
KbdInteractiveAuthentication no
PubkeyAuthentication yes
MaxAuthTries 3
EOF
sshd -t && systemctl reload ssh

echo "== Firewall: SSH, HTTP, HTTPS (TCP + UDP for HTTP/3)"
ufw default deny incoming
ufw default allow outgoing
ufw allow OpenSSH
ufw allow 80/tcp
ufw allow 443/tcp
ufw allow 443/udp
ufw --force enable

echo "== fail2ban for SSH"
cat > /etc/fail2ban/jail.d/sshd.local <<'EOF'
[sshd]
enabled = true
maxretry = 5
bantime = 1h
EOF
systemctl enable --now fail2ban
systemctl restart fail2ban

echo "== Docker Engine (official repository)"
if ! command -v docker >/dev/null; then
  install -m 0755 -d /etc/apt/keyrings
  curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" \
    > /etc/apt/sources.list.d/docker.list
  apt-get update -q
  apt-get install -yq docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
fi
# Docker publishes ports past ufw; only Caddy publishes ports (80/443), everything else stays internal.
cat > /etc/docker/daemon.json <<'EOF'
{
  "log-driver": "json-file",
  "log-opts": { "max-size": "20m", "max-file": "5" },
  "live-restore": true
}
EOF
systemctl restart docker
usermod -aG docker "$admin_user"

echo "== Deploy directory"
install -d -m 750 -o "$admin_user" -g "$admin_user" "$root" "$root/deploy"
cp -rn "$(dirname "$0")/../." "$root/deploy/"
chown -R "$admin_user:$admin_user" "$root"
chmod +x "$root/deploy/scripts/"*.sh

echo "== Nightly backup timer (02:30 Africa/Nairobi = 23:30 UTC)"
cat > /etc/systemd/system/phronesis-backup.service <<EOF
[Unit]
Description=Phronesis nightly backup
After=docker.service

[Service]
Type=oneshot
User=$admin_user
ExecStart=$root/deploy/scripts/backup.sh
EOF
cat > /etc/systemd/system/phronesis-backup.timer <<'EOF'
[Unit]
Description=Run the Phronesis backup nightly

[Timer]
OnCalendar=*-*-* 23:30:00 UTC
Persistent=true
RandomizedDelaySec=10m

[Install]
WantedBy=timers.target
EOF
systemctl daemon-reload
systemctl enable phronesis-backup.timer

echo
echo "Done. Next (as $admin_user): create the .env/api.*.env files and backup.env in $root/deploy (chmod 600),"
echo "log in to GHCR (docker login ghcr.io), then follow docs/runbooks/deploy.md for the first deploy."
echo "The backup timer starts working once backup.env exists: systemctl start phronesis-backup.timer"
