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

# Walk the configuration in the order sshd reads it, expanding Include in place and carrying the Match state across files.
# Conservative by design (E350-3): once any Match has started, everything after it counts as conditional, and the supported
# Include form is narrow. These refuse rather than risk a missed condition:
#   - an Include inside a Match block (in any file);
#   - an Include inside an included file (nested);
#   - a relative or quoted Include path.
refuse() { echo "Refusing: $1 Simplify the sshd configuration, then rerun." >&2; exit 4; }
in_match=0
scan_file() { # file depth
  local file="$1" depth="$2" line key value
  while IFS= read -r line || [[ -n "$line" ]]; do
    line="${line%%#*}"
    # E350-8: sshd accepts "Keyword value", "Keyword=value", "Keyword = value" and a quoted keyword. Normalise all of them
    # before dispatch: split at the first "=" or whitespace after the keyword, then drop quotes from the keyword.
    line="${line#"${line%%[![:space:]]*}"}"
    if [[ "$line" =~ ^([^[:space:]=]+)[[:space:]]*=[[:space:]]*(.*)$ ]]; then
      key="${BASH_REMATCH[1]}"; value="${BASH_REMATCH[2]}"
    else
      read -r key value <<<"$line" || true
    fi
    key="${key//\"/}"; key="${key//\'/}"
    [[ -z "${key:-}" ]] && continue
    case "${key,,}" in
      match) in_match=1 ;;
      include)
        [[ $in_match -eq 0 ]] || refuse "an Include inside a Match block ($file)."
        [[ $depth -eq 0 ]] || refuse "a nested Include ($file)."
        local pattern
        for pattern in $value; do
          [[ "$pattern" == /* ]] || refuse "a relative Include path ($pattern in $file)."
          [[ "$pattern" != *\"* && "$pattern" != *\'* ]] || refuse "a quoted Include path ($file)."
          local f
          for f in $pattern; do [[ -f "$f" ]] && scan_file "$f" 1; done
        done ;;
      passwordauthentication|kbdinteractiveauthentication|challengeresponseauthentication)
        # Quotes are valid sshd syntax ("yes"), so strip them; then inside a Match accept only exactly "no", whatever the spelling.
        local v="${value,,}"; v="${v//\"/}"; v="${v//\'/}"; v="${v%%[[:space:]]*}"
        if [[ $in_match -eq 1 && "$v" != "no" ]]; then
          refuse "a Match block sets password or keyboard-interactive login to something other than no ($file)."
        fi ;;
    esac
  done < "$file"
}
scan_file "$CONFIG" 0

if [[ -z "$USERS" ]]; then
  USERS="root $(awk -F: '$7 !~ /(nologin|false|sync|shutdown|halt)$/ && $1 != "root" { printf "%s ", $1 }' /etc/passwd)"
fi
# A defence in depth beside the static scan: several client addresses (tailnet, private, public, loopback) for every account.
for u in $USERS; do
  for addr in 100.64.0.1 100.101.102.103 10.0.0.5 192.168.1.20 203.0.113.9 127.0.0.1; do
    effective=$("$SSHD" -T -f "$CONFIG" -C "user=$u,host=client,addr=$addr")
    if ! grep -qx "passwordauthentication no" <<<"$effective" || ! grep -qx "kbdinteractiveauthentication no" <<<"$effective"; then
      echo "Refusing: password or keyboard-interactive login is effective for $u from $addr." >&2
      exit 4
    fi
  done
done
echo "Keys-only SSH holds for: $USERS"
