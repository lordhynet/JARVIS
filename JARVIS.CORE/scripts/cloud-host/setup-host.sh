#!/usr/bin/env bash
# ADR 0078 slice 3: prepare one Ubuntu LTS VM to run JARVIS Core privately. Idempotent; run as root from the provider console or
# over Tailscale. It installs packages, enables Docker at boot, limits logs, turns on unattended security updates, hardens SSH and,
# only once Tailscale is up, closes every inbound port except the tailnet interface. It never starts JARVIS, copies settings or
# touches data. --dry-run prints every command instead of running it.
set -euo pipefail

DRY_RUN=0
for arg in "$@"; do
  case "$arg" in
    --dry-run) DRY_RUN=1 ;;
    *) echo "Unknown argument: $arg (use --dry-run or nothing)" >&2; exit 2 ;;
  esac
done

run() { if [[ $DRY_RUN -eq 1 ]]; then printf 'DRY-RUN:'; printf ' %q' "$@"; printf '\n'; else "$@"; fi; }
write_file() { # path mode content
  if [[ $DRY_RUN -eq 1 ]]; then printf 'DRY-RUN: write %s (mode %s)\n%s\n' "$1" "$2" "$3"; return; fi
  install -d -m 0755 "$(dirname "$1")"; printf '%s\n' "$3" > "$1"; chmod "$2" "$1"
}

if [[ $DRY_RUN -eq 0 ]]; then
  [[ $EUID -eq 0 ]] || { echo "Run as root (sudo)." >&2; exit 1; }
  . /etc/os-release
  [[ "${ID:-}" == "ubuntu" ]] || { echo "This script supports Ubuntu LTS only." >&2; exit 1; }
  CODENAME="$VERSION_CODENAME"; UBUNTU_VERSION="$VERSION_ID"
else
  CODENAME="noble"; UBUNTU_VERSION="24.04"
fi

echo "== Packages (Ubuntu archive): Docker, Compose, age, jq, ufw, unattended upgrades"
run apt-get update
run env DEBIAN_FRONTEND=noninteractive apt-get install -y docker.io docker-compose-v2 age jq ufw unattended-upgrades curl ca-certificates gnupg

echo "== Tailscale (signed vendor repository)"
run install -d -m 0755 /usr/share/keyrings
run curl -fsSL -o /usr/share/keyrings/tailscale-archive-keyring.gpg "https://pkgs.tailscale.com/stable/ubuntu/${CODENAME}.noarmor.gpg"
write_file /etc/apt/sources.list.d/tailscale.list 0644 \
  "deb [signed-by=/usr/share/keyrings/tailscale-archive-keyring.gpg] https://pkgs.tailscale.com/stable/ubuntu ${CODENAME} main"

echo "== PowerShell 7 (signed Microsoft repository), so the existing deploy and backup scripts run unchanged"
run curl -fsSL -o /tmp/packages-microsoft-prod.deb "https://packages.microsoft.com/config/ubuntu/${UBUNTU_VERSION}/packages-microsoft-prod.deb"
run dpkg -i /tmp/packages-microsoft-prod.deb
run apt-get update
run env DEBIAN_FRONTEND=noninteractive apt-get install -y tailscale powershell

echo "== Docker starts at boot, with bounded logs"
write_file /etc/docker/daemon.json 0644 '{ "log-driver": "json-file", "log-opts": { "max-size": "10m", "max-file": "5" } }'
run systemctl enable --now containerd docker
run systemctl restart docker

echo "== Unattended security updates, rebooting at 03:15 when needed"
write_file /etc/apt/apt.conf.d/20auto-upgrades 0644 'APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Unattended-Upgrade "1";'
write_file /etc/apt/apt.conf.d/52jarvis-unattended 0644 'Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "03:15";'

echo "== SSH: keys only, verified on the effective configuration"
HERE="$(cd "$(dirname "$0")" && pwd)"
run install -m 0644 "$HERE/sshd-00-jarvis.conf" /etc/ssh/sshd_config.d/00-jarvis.conf
run rm -f /etc/ssh/sshd_config.d/60-jarvis.conf
if [[ $DRY_RUN -eq 0 ]]; then
  sshd -t || { echo "sshd configuration is invalid; not reloading." >&2; exit 4; }
  # Check the effective values for the admin login and for any user; a Match block or file that re-enables passwords refuses.
  for ctx in "user=root,host=admin,addr=100.64.0.1" "user=nobody,host=other,addr=100.64.0.2"; do
    effective=$(sshd -T -C "$ctx")
    if ! grep -qx "passwordauthentication no" <<<"$effective" || ! grep -qx "kbdinteractiveauthentication no" <<<"$effective"; then
      echo "Refusing: another sshd setting re-enables password or keyboard-interactive login ($ctx). Remove it, then rerun." >&2
      exit 4
    fi
  done
fi
run systemctl reload ssh

echo "== Private settings directory (owner-only)"
run install -d -m 0700 -o root -g root /opt/jarvis

echo "== Disk warning at 80% (hourly, to the system journal)"
write_file /etc/cron.hourly/jarvis-disk 0755 '#!/bin/sh
used=$(df --output=pcent / | tail -1 | tr -dc 0-9)
[ "$used" -ge 80 ] && logger -p user.warning -t jarvis-disk "Root disk is ${used}% full" || true'

echo "== Firewall: only the tailnet interface may connect"
if [[ $DRY_RUN -eq 0 ]] && ! tailscale status >/dev/null 2>&1; then
  echo "Tailscale is not up. Run: tailscale up --ssh=false --advertise-tags=tag:jarvis-isolated" >&2
  echo "then run this script again. The firewall was NOT enabled, so you are not locked out." >&2
  exit 3
fi
run ufw default deny incoming
run ufw default allow outgoing
run ufw allow in on tailscale0
run ufw --force enable

echo "Done. Next: follow docs/CLOUD_HOST_RUNBOOK.md. Nothing has been started and no settings or data were copied."
