#!/usr/bin/env bash
# ADR 0078 §2 and §5: set this host's private HTTPS to match its hosting role. Fail-closed:
#   --role isolated       removes every Tailscale Serve and Funnel configuration, so ordinary devices have no HTTPS name to use.
#   --role authoritative  requires Hosting:Role to be exactly "authoritative" in the settings file, then serves HTTPS on the tailnet
#                         only (never Funnel) to Core's local port.
# Any other role, a missing settings file or a mismatch refuses and changes nothing. --dry-run prints the commands instead.
set -euo pipefail

ROLE=""; SETTINGS="/opt/jarvis/appsettings.json"; DRY_RUN=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --role) ROLE="${2-}"; shift 2 ;;
    --settings) SETTINGS="${2-}"; shift 2 ;;
    --dry-run) DRY_RUN=1; shift ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

run() { if [[ $DRY_RUN -eq 1 ]]; then printf 'DRY-RUN:'; printf ' %q' "$@"; printf '\n'; else "$@"; fi; }

case "$ROLE" in
  isolated)
    run tailscale funnel reset
    run tailscale serve reset
    echo "Isolated: no Serve or Funnel. Only the admin device reaches this host (tag:jarvis-isolated)."
    ;;
  authoritative)
    [[ -f "$SETTINGS" ]] || { echo "Settings file not found: $SETTINGS" >&2; exit 4; }
    configured=$(jq -r '.Hosting.Role // empty' "$SETTINGS")
    [[ "$configured" == "authoritative" ]] || { echo "Refusing: Hosting:Role in $SETTINGS is \"$configured\", not \"authoritative\"." >&2; exit 5; }
    # The published host port (compose maps 127.0.0.1:Server:HttpPort to the container), as backend-configuration.ps1 uses.
    # E350-4: a JSON integer from 1 to 65535, checked before any reset, so a bad value never replaces a working route.
    host_port=$(jq -r 'if (.Server.HttpPort|type) == "number" and (.Server.HttpPort|floor) == .Server.HttpPort
                       and .Server.HttpPort >= 1 and .Server.HttpPort <= 65535 then (.Server.HttpPort|tostring) else "invalid" end' "$SETTINGS")
    [[ "$host_port" =~ ^[1-9][0-9]{0,4}$ ]] || { echo "Refusing: Server:HttpPort must be a whole number from 1 to 65535." >&2; exit 6; }
    run tailscale funnel reset
    run tailscale serve reset
    run tailscale serve --bg --https=443 "http://127.0.0.1:${host_port}"
    echo "Authoritative: tailnet HTTPS on 443 to 127.0.0.1:${host_port}. Funnel stays off."
    ;;
  *)
    echo "Refusing: --role must be exactly \"isolated\" or \"authoritative\"." >&2
    exit 2
    ;;
esac
