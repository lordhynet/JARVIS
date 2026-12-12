#!/usr/bin/env bash
# ADR 0078 E350-3: refuse unless keys-only SSH holds for every login context we can know about.
#   1. sshd -t must accept the configuration.
#   2. Static scan: no Match block in the configuration or its included files may set PasswordAuthentication,
#      KbdInteractiveAuthentication or ChallengeResponseAuthentication to yes. Match conditions (users, groups, addresses) can't be
#      enumerated, so any conditional re-enabling refuses.
#   3. Effective check: for root and every account with a login shell (or the --users list), sshd -T reports both settings "no".
# Exit 0 = keys-only; 4 = a conflict (named on stderr). It changes nothing.
#   check-sshd.sh [--config /etc/ssh/sshd_config] [--sshd /usr/sbin/sshd] [--users "root ubuntu"]
set -euo pipefail

CONFIG="/etc/ssh/sshd_config"; SSHD="/usr/sbin/sshd"; USERS=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --config) CONFIG="${2-}"; shift 2 ;;
    --sshd) SSHD="${2-}"; shift 2 ;;
    --users) USERS="${2-}"; shift 2 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

"$SSHD" -t -f "$CONFIG" || { echo "Refusing: sshd rejects the configuration." >&2; exit 4; }

# The configuration file and everything its Include lines name, in order.
files=("$CONFIG")
while read -r pattern; do
  for f in $pattern; do [[ -f "$f" ]] && files+=("$f"); done
done < <(grep -iE '^[[:space:]]*Include[[:space:]]+' "$CONFIG" | awk '{ for (i = 2; i <= NF; i++) print $i }')

for f in "${files[@]}"; do
  if awk 'BEGIN { m = 0; bad = 0 }
          tolower($1) == "match" { m = 1; next }
          m && tolower($1) ~ /^(passwordauthentication|kbdinteractiveauthentication|challengeresponseauthentication)$/ && tolower($2) == "yes" { bad = 1 }
          END { exit bad }' "$f"; then :; else
    echo "Refusing: a Match block in $f re-enables password or keyboard-interactive login. Remove it, then rerun." >&2
    exit 4
  fi
done

if [[ -z "$USERS" ]]; then
  USERS="root $(awk -F: '$7 !~ /(nologin|false|sync|shutdown|halt)$/ && $1 != "root" { printf "%s ", $1 }' /etc/passwd)"
fi
for u in $USERS; do
  effective=$("$SSHD" -T -f "$CONFIG" -C "user=$u,host=jarvis-admin,addr=100.64.0.1")
  if ! grep -qx "passwordauthentication no" <<<"$effective" || ! grep -qx "kbdinteractiveauthentication no" <<<"$effective"; then
    echo "Refusing: password or keyboard-interactive login is effective for $u." >&2
    exit 4
  fi
done
echo "Keys-only SSH holds for: $USERS"
