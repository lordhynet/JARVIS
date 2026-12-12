#!/usr/bin/env bash
# ADR 0078 E350-1: install the private settings so the non-root Core container can read them and nobody else can.
# The file is owned by root, group = the image's application group, mode 0640. Core runs as the image's APP_UID (Dockerfile
# "USER $APP_UID"), so the UID/GID are read from the image itself unless given. After installing, it proves the container identity
# can read the file and an unrelated identity (65534, nobody) cannot. It refuses a role other than "isolated" or "authoritative".
#   install-settings.sh <source.json> --image <image> [--target /opt/jarvis/appsettings.json] [--uid N --gid N]
#                       [--verify docker|setpriv] [--dry-run]
set -euo pipefail

SOURCE=""; IMAGE=""; TARGET="/opt/jarvis/appsettings.json"; UID_="" ; GID_=""; VERIFY="docker"; DRY_RUN=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --image) IMAGE="${2-}"; shift 2 ;;
    --target) TARGET="${2-}"; shift 2 ;;
    --uid) UID_="${2-}"; shift 2 ;;
    --gid) GID_="${2-}"; shift 2 ;;
    --verify) VERIFY="${2-}"; shift 2 ;;
    --dry-run) DRY_RUN=1; shift ;;
    -*) echo "Unknown argument: $1" >&2; exit 2 ;;
    *) [[ -z "$SOURCE" ]] || { echo "Give one source file." >&2; exit 2; }; SOURCE="$1"; shift ;;
  esac
done

run() { if [[ $DRY_RUN -eq 1 ]]; then printf 'DRY-RUN:'; printf ' %q' "$@"; printf '\n'; else "$@"; fi; }

[[ -f "$SOURCE" ]] || { echo "Settings file not found: $SOURCE" >&2; exit 4; }
[[ "$VERIFY" == "docker" || "$VERIFY" == "setpriv" ]] || { echo "--verify must be docker or setpriv." >&2; exit 2; }
role=$(jq -r 'if (.Hosting.Role|type) == "string" then .Hosting.Role else "<not a string>" end' "$SOURCE")
[[ "$role" == "isolated" || "$role" == "authoritative" ]] || { echo "Refusing: Hosting:Role must be exactly \"isolated\" or \"authoritative\"." >&2; exit 5; }

if [[ -z "$UID_" || -z "$GID_" ]]; then
  [[ -n "$IMAGE" ]] || { echo "Give --image (to read its application user) or both --uid and --gid." >&2; exit 2; }
  if [[ $DRY_RUN -eq 1 ]]; then
    # E350-6: a preview runs nothing, not even Docker. It shows the lookups and installs with placeholders.
    printf 'DRY-RUN: docker run --rm --log-driver none --entrypoint id %q -u   (application UID, not run in a preview)\n' "$IMAGE"
    printf 'DRY-RUN: docker run --rm --log-driver none --entrypoint id %q -g   (application GID, not run in a preview)\n' "$IMAGE"
    UID_="<image-uid>"; GID_="<image-gid>"
  else
    UID_=$(docker run --rm --log-driver none --entrypoint id "$IMAGE" -u)
    GID_=$(docker run --rm --log-driver none --entrypoint id "$IMAGE" -g)
  fi
fi
if [[ "$UID_" != "<image-uid>" ]]; then
  [[ "$UID_" =~ ^[1-9][0-9]*$ && "$GID_" =~ ^[1-9][0-9]*$ ]] || { echo "Refusing: the application UID/GID must be non-root numbers." >&2; exit 6; }
fi

# A missing directory is created owner-only. An existing one keeps its mode: the container reads the file through a bind mount,
# so only the file's own owner, group and mode decide access.
[[ -d "$(dirname "$TARGET")" ]] || run install -d -m 0700 -o root -g root "$(dirname "$TARGET")"
run install -o root -g "$GID_" -m 0640 "$SOURCE" "$TARGET"

[[ $DRY_RUN -eq 1 ]] && { echo "PREVIEW ONLY, nothing verified: would check read access for ${UID_}:${GID_} and refusal for 65534:65534."; exit 0; }

can_read() { # uid gid
  if [[ "$VERIFY" == "docker" ]]; then
    # E350-5: the bytes are discarded inside the container and logging is off, so no setting ever reaches a log or stream.
    docker run --rm --log-driver none --user "$1:$2" --entrypoint sh -v "$TARGET:/probe:ro" "$IMAGE" \
      -c 'cat /probe >/dev/null 2>&1' >/dev/null 2>&1
  else
    setpriv --reuid="$1" --regid="$2" --clear-groups cat "$TARGET" >/dev/null 2>&1
  fi
}
can_read "$UID_" "$GID_" || { echo "FAILED: the application identity ${UID_}:${GID_} cannot read $TARGET." >&2; exit 7; }
if can_read 65534 65534; then echo "FAILED: an unrelated identity can read $TARGET." >&2; exit 8; fi
echo "Installed $TARGET (root:${GID_} 0640). Readable by ${UID_}:${GID_}; not by 65534."
