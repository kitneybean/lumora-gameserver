#!/usr/bin/env bash
# Installs a locally built agent as a separate, non-updatable test service.
# This deliberately does not replace or modify the stable lumora-agent service.
set -euo pipefail

INSTALL_DIR=/opt/lumora-agent-test
DATA_DIR=/var/lib/lumora-agent-test
CONFIG_DIR=/etc/lumora-agent-test
CONFIG_FILE="$CONFIG_DIR/agent.json"
SERVICE=lumora-agent-test
SERVICE_USER=lumora-agent-test
UNIT="/etc/systemd/system/$SERVICE.service"

usage() {
  echo "Usage: sudo $0 --binary PATH --sha256 HASH --url https://SITE --name NAME" >&2
  exit 2
}

BINARY="" EXPECTED_SHA256="" SITE_URL="" TOKEN="" NAME=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --binary) BINARY="${2:-}"; shift 2 ;;
    --sha256) EXPECTED_SHA256="${2:-}"; shift 2 ;;
    --url) SITE_URL="${2:-}"; shift 2 ;;
    --name) NAME="${2:-}"; shift 2 ;;
    *) usage ;;
  esac
done

[[ "$(id -u)" = 0 ]] || { echo "Run with sudo." >&2; exit 1; }
[[ -n "$BINARY" && -n "$EXPECTED_SHA256" && -n "$SITE_URL" && -n "$NAME" ]] || usage
[[ "$EXPECTED_SHA256" =~ ^[[:xdigit:]]{64}$ ]] || { echo "Invalid SHA-256." >&2; exit 1; }
[[ "$SITE_URL" =~ ^https://[A-Za-z0-9.-]+(:[0-9]{1,5})?(/[A-Za-z0-9._~/-]*)?$ ]] || { echo "The site URL must be a valid HTTPS origin." >&2; exit 1; }
[[ "$NAME" =~ ^[A-Za-z0-9._-]{2,64}$ ]] || { echo "Invalid test agent name." >&2; exit 1; }
[[ -f "$BINARY" && ! -L "$BINARY" && -r "$BINARY" ]] || { echo "Candidate binary must be a readable regular file, not a symlink." >&2; exit 1; }
[[ -r /dev/tty ]] || { echo "An interactive terminal is required to enter the one-time token safely." >&2; exit 1; }
printf 'One-time agent token (input hidden): ' >/dev/tty
IFS= read -r -s TOKEN </dev/tty
printf '\n' >/dev/tty
[[ "$TOKEN" =~ ^lmj_[A-Za-z0-9_-]{32}$ ]] || { unset TOKEN; echo "Invalid one-time agent token." >&2; exit 1; }
command -v systemctl >/dev/null || { echo "systemd is required." >&2; exit 1; }
command -v runuser >/dev/null || { echo "runuser is required." >&2; exit 1; }
[[ "$(stat -fc %T /sys/fs/cgroup)" == cgroup2fs ]] || { echo "Unified cgroup v2 is required for resource-limited test servers." >&2; exit 1; }

if getent passwd "$SERVICE_USER" >/dev/null || systemctl cat "$SERVICE" >/dev/null 2>&1 \
  || [[ -e "$INSTALL_DIR" || -e "$DATA_DIR" || -e "$CONFIG_DIR" || -e "$UNIT" ]]; then
  echo "A test agent installation already exists; refusing to overwrite it." >&2
  exit 1
fi

ACTUAL_SHA256="$(sha256sum "$BINARY" | awk '{print $1}')"
[[ "${ACTUAL_SHA256,,}" == "${EXPECTED_SHA256,,}" ]] || { echo "Candidate binary checksum does not match." >&2; exit 1; }
VERSION="$("$BINARY" version)"
[[ "$VERSION" =~ ^[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$ ]] || { echo "Candidate returned an invalid version." >&2; exit 1; }

useradd --system --user-group --home-dir "$DATA_DIR" --shell /usr/sbin/nologin "$SERVICE_USER"
install -d -o root -g root -m 755 "$INSTALL_DIR"
install -o root -g root -m 755 "$BINARY" "$INSTALL_DIR/lumora-agent"
install -d -o "$SERVICE_USER" -g "$SERVICE_USER" -m 750 "$DATA_DIR"
install -d -o "$SERVICE_USER" -g "$SERVICE_USER" -m 700 "$CONFIG_DIR"

# The one-time join token is passed only to the local registration process and is never written to logs.
if ! runuser -u "$SERVICE_USER" -- "$INSTALL_DIR/lumora-agent" register \
  --url "$SITE_URL" --token "$TOKEN" --name "$NAME" --config "$CONFIG_FILE" --data "$DATA_DIR"; then
  if [[ -e "$CONFIG_FILE" || -e "$CONFIG_FILE.tmp" ]]; then
    echo "Registration may have reached the site; config files were kept for recovery." >&2
  else
    userdel "$SERVICE_USER" || true
    rm -f "$INSTALL_DIR/lumora-agent"
    rmdir "$INSTALL_DIR" "$CONFIG_DIR" "$DATA_DIR" 2>/dev/null || true
    echo "Registration failed before a config was written; local test-agent setup was cleaned." >&2
  fi
  exit 1
fi
unset TOKEN
chown root:"$SERVICE_USER" "$CONFIG_FILE"
chmod 640 "$CONFIG_FILE"
chown root:"$SERVICE_USER" "$CONFIG_DIR"
chmod 750 "$CONFIG_DIR"

cat > "$UNIT" <<UNIT_CONTENT
[Unit]
Description=Lumora Agent (isolated test instance)
After=network-online.target
Wants=network-online.target

[Service]
User=$SERVICE_USER
Group=$SERVICE_USER
ExecStart=$INSTALL_DIR/lumora-agent run --config $CONFIG_FILE
Restart=always
RestartSec=5
KillMode=mixed
TimeoutStopSec=180
NoNewPrivileges=true
Delegate=cpu memory pids
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true
ReadWritePaths=$DATA_DIR
LimitNOFILE=65536

[Install]
WantedBy=multi-user.target
UNIT_CONTENT
chmod 644 "$UNIT"
systemctl daemon-reload
systemctl enable --now "$SERVICE"

DELEGATE="$(systemctl show -p Delegate --value "$SERVICE")"
for controller in cpu memory pids; do
  [[ " $DELEGATE " == *" $controller "* ]] || {
    echo "Service started without required cgroup delegation ($controller)." >&2
    echo "Inspect: systemctl show -p Delegate $SERVICE" >&2
    exit 1
  }
done

for attempt in $(seq 1 30); do
  [[ -s "$DATA_DIR/agent-connected-version" ]] && break
  if ! systemctl is-active --quiet "$SERVICE"; then
    echo "The test-agent service stopped before connecting. Inspect its systemd journal." >&2
    exit 1
  fi
  sleep 2
done
if [[ ! -s "$DATA_DIR/agent-connected-version" ]]; then
  echo "The test-agent service is running but has not connected within 60 seconds." >&2
  echo "Inspect: journalctl -u $SERVICE -n 100 --no-pager" >&2
  exit 1
fi

echo "Isolated test agent $NAME installed (version $VERSION)."
echo "Stable service lumora-agent was not modified. This candidate has no release updater."
echo "Check: systemctl status $SERVICE; journalctl -u $SERVICE -n 100 --no-pager"
