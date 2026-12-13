#!/usr/bin/env bash
# Installs an unpublished candidate into the isolated test-agent service only.
# Run through sudo from the SSH account that owns the uploaded candidate binary.
set -euo pipefail

INSTALL_DIR=/opt/lumora-agent-test
SERVICE=lumora-agent-test.service
SERVICE_USER=lumora-agent-test
CONFIG_FILE=/etc/lumora-agent-test/agent.json
DATA_DIR=/var/lib/lumora-agent-test
STATE_DIR=/var/lib/lumora-agent-test-updater
HEALTH_FILE="$DATA_DIR/agent-connected-version"
TRUSTED_SCRIPT=/usr/local/sbin/lumora-update-test-agent

usage() {
  echo "Usage: sudo $0 --binary PATH --sha256 HASH --version MAJOR.MINOR.PATCH" >&2
  exit 2
}

BINARY="" EXPECTED_SHA256="" EXPECTED_VERSION=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --binary) BINARY="${2:-}"; shift 2 ;;
    --sha256) EXPECTED_SHA256="${2:-}"; shift 2 ;;
    --version) EXPECTED_VERSION="${2:-}"; shift 2 ;;
    *) usage ;;
  esac
done

[[ "$(id -u)" == 0 ]] || { echo "Run with sudo." >&2; exit 1; }
[[ ! -L "${BASH_SOURCE[0]}" ]] || { echo "The updater must not be invoked through a symlink." >&2; exit 1; }
SCRIPT_PATH="$(realpath -e -- "${BASH_SOURCE[0]}")"
[[ "$SCRIPT_PATH" == "$TRUSTED_SCRIPT" && "$(stat -c '%U' "$SCRIPT_PATH")" == root ]] \
  || { echo "Install the updater as root at $TRUSTED_SCRIPT before running it." >&2; exit 1; }
SCRIPT_MODE="$(stat -c '%a' "$SCRIPT_PATH")"
(( (8#$SCRIPT_MODE & 0022) == 0 )) || { echo "The updater must not be group- or world-writable." >&2; exit 1; }
for directory in /usr/local /usr/local/sbin; do
  [[ "$(stat -c '%U' "$directory")" == root ]] \
    || { echo "Untrusted updater directory: $directory is not root-owned." >&2; exit 1; }
  DIRECTORY_MODE="$(stat -c '%a' "$directory")"
  (( (8#$DIRECTORY_MODE & 0022) == 0 )) \
    || { echo "Untrusted updater directory: $directory is group- or world-writable." >&2; exit 1; }
done
[[ -n "$BINARY" && "$EXPECTED_SHA256" =~ ^[[:xdigit:]]{64}$ \
  && "$EXPECTED_VERSION" =~ ^[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$ ]] || usage
[[ -n "${SUDO_USER:-}" && "$SUDO_USER" != root ]] || { echo "Run this command through sudo from the candidate owner's account." >&2; exit 1; }

CANDIDATE="$(realpath -e -- "$BINARY")"
CANDIDATE_OWNER="$(stat -c '%U' "$CANDIDATE")"
CANDIDATE_HOME="$(getent passwd "$CANDIDATE_OWNER" | cut -d: -f6)"
[[ -n "$CANDIDATE_HOME" && "$CANDIDATE_OWNER" != root && "$CANDIDATE" == "$CANDIDATE_HOME"/* \
  && "$CANDIDATE_OWNER" == "$SUDO_USER" \
  && -f "$CANDIDATE" && ! -L "$BINARY" ]] \
  || { echo "Candidate must be a regular file in the invoking sudo user's home and owned by that user." >&2; exit 1; }

[[ -x "$INSTALL_DIR/lumora-agent" && -f "$CONFIG_FILE" && ! -L "$CONFIG_FILE" \
  && "$(stat -c '%U' "$CONFIG_FILE")" == root ]] || { echo "Test-agent binary or root-owned config is missing." >&2; exit 1; }
CONFIG_DATA_DIR="$(python3 - "$CONFIG_FILE" <<'PY'
import json, sys
with open(sys.argv[1], encoding="utf-8") as source:
    data = json.load(source)
print(data.get("DataPath", ""))
PY
)"
[[ "$CONFIG_DATA_DIR" == "$DATA_DIR" ]] || { echo "Test-agent config points at an unexpected data directory." >&2; exit 1; }
EXEC_START="$(systemctl show -p ExecStart --value "$SERVICE")"
[[ "$EXEC_START" == *"$INSTALL_DIR/lumora-agent"* && "$EXEC_START" == *"$CONFIG_FILE"* \
  && "$(systemctl show -p User --value "$SERVICE")" == "$SERVICE_USER" ]] \
  || { echo "Refusing to update a unit that does not target the dedicated test-agent paths and user." >&2; exit 1; }
[[ "$(systemctl show -p ActiveState --value "$SERVICE")" == active ]] \
  || { echo "The isolated test-agent service must be active before updating." >&2; exit 1; }
[[ -d "$DATA_DIR" && ! -L "$DATA_DIR" && "$(stat -c '%U' "$DATA_DIR")" == "$SERVICE_USER" ]] \
  || { echo "Test-agent data directory is invalid." >&2; exit 1; }

exec 9>/run/lock/lumora-agent-test-update.lock
flock -n 9 || { echo "Another test-agent update is already running." >&2; exit 1; }

TMP="$(mktemp -d /var/tmp/lumora-agent-test-update.XXXXXX)"
trap 'rm -rf "$TMP"' EXIT
chown root:"$SERVICE_USER" "$TMP"
chmod 750 "$TMP"
install -d -o root -g "$SERVICE_USER" -m 750 "$TMP/candidate"
install -o root -g "$SERVICE_USER" -m 550 "$CANDIDATE" "$TMP/candidate/lumora-agent"
ACTUAL_SHA256="$(sha256sum "$TMP/candidate/lumora-agent" | cut -d' ' -f1)"
[[ "${ACTUAL_SHA256,,}" == "${EXPECTED_SHA256,,}" ]] || { echo "Candidate SHA-256 does not match." >&2; exit 1; }

CANDIDATE_VERSION="$(runuser -u "$SERVICE_USER" -- "$TMP/candidate/lumora-agent" version)"
[[ "$CANDIDATE_VERSION" == "$EXPECTED_VERSION" ]] || { echo "Candidate version does not match --version." >&2; exit 1; }
CURRENT_VERSION="$(runuser -u "$SERVICE_USER" -- "$INSTALL_DIR/lumora-agent" version)"
[[ "$CURRENT_VERSION" =~ ^[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$ ]] || { echo "Installed test-agent version is not recognized." >&2; exit 1; }
[[ "$(printf '%s\n%s\n' "$CURRENT_VERSION" "$CANDIDATE_VERSION" | sort -V | tail -n 1)" == "$CANDIDATE_VERSION" \
  && "$CURRENT_VERSION" != "$CANDIDATE_VERSION" ]] || { echo "Candidate must be newer than the installed test-agent." >&2; exit 1; }

install -d -o root -g root -m 700 "$STATE_DIR"
install -o root -g root -m 755 "$INSTALL_DIR/lumora-agent" "$STATE_DIR/lumora-agent.previous.new"
mv -f "$STATE_DIR/lumora-agent.previous.new" "$STATE_DIR/lumora-agent.previous"
install -o root -g root -m 755 "$TMP/candidate/lumora-agent" "$INSTALL_DIR/lumora-agent.new"

systemctl stop "$SERVICE"
rm -f "$HEALTH_FILE"
mv -f "$INSTALL_DIR/lumora-agent.new" "$INSTALL_DIR/lumora-agent"
systemctl start "$SERVICE" || true

healthy=0
for _ in {1..60}; do
  if ! systemctl is-active --quiet "$SERVICE"; then
    break
  fi
  if [[ -f "$HEALTH_FILE" ]] && [[ "$(cat "$HEALTH_FILE")" == "$CANDIDATE_VERSION" ]]; then
    healthy=1
    break
  fi
  sleep 1
done

if [[ "$healthy" != 1 ]]; then
  echo "Candidate did not connect as version $CANDIDATE_VERSION; restoring $CURRENT_VERSION." >&2
  systemctl stop "$SERVICE" 2>/dev/null || true
  install -o root -g root -m 755 "$STATE_DIR/lumora-agent.previous" "$INSTALL_DIR/lumora-agent.restore"
  mv -f "$INSTALL_DIR/lumora-agent.restore" "$INSTALL_DIR/lumora-agent"
  rm -f "$HEALTH_FILE"
  systemctl start "$SERVICE" || true
  for _ in {1..60}; do
    if systemctl is-active --quiet "$SERVICE" && [[ -f "$HEALTH_FILE" ]] \
      && [[ "$(cat "$HEALTH_FILE")" == "$CURRENT_VERSION" ]]; then
      echo "Previous test agent restored and connected." >&2
      exit 1
    fi
    sleep 1
  done
  echo "Rollback binary restored; the previous agent did not confirm connection. Inspect journalctl -u $SERVICE." >&2
  exit 1
fi

echo "Isolated test agent updated to $CANDIDATE_VERSION. Previous binary is saved in $STATE_DIR."
echo "Stable lumora-agent.service and game-server services were not changed."
