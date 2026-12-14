#!/usr/bin/env bash
# Exercises the isolated test-agent updater in a disposable Linux container.
# systemctl is mocked; this does not replace the live systemd-host smoke test.
set -euo pipefail

if [[ "$(id -u)" != 0 || ! -f /.dockerenv ]]; then
  echo "Run this smoke test as root inside a disposable Docker container." >&2
  exit 2
fi

MODE="${1:?Usage: update-test-agent-container-smoke.sh success|bad-hash|rollback}"
case "$MODE" in success|bad-hash|rollback) ;; *) echo "Unknown mode: $MODE" >&2; exit 2 ;; esac

SERVICE=lumora-agent-test.service
INSTALL_DIR=/opt/lumora-agent-test
DATA_DIR=/var/lib/lumora-agent-test
CONFIG_FILE=/etc/lumora-agent-test/agent.json
STATE_DIR=/var/lib/lumora-agent-test-updater
HEALTH_FILE="$DATA_DIR/agent-connected-version"
TRUSTED_UPDATER=/usr/local/sbin/lumora-update-test-agent
install -o root -g root -m 0755 /repo/deploy/update-test-agent.sh "$TRUSTED_UPDATER"
UPDATER="$TRUSTED_UPDATER"

userdel -r -f lumora-agent-test >/dev/null 2>&1 || true
userdel -r -f lumora-gameops >/dev/null 2>&1 || true
rm -rf "$INSTALL_DIR" /etc/lumora-agent-test "$DATA_DIR" "$STATE_DIR" /tmp/mock-systemctl /tmp/mockbin
useradd --create-home --shell /bin/bash lumora-agent-test
useradd --create-home --shell /bin/bash lumora-gameops
mkdir -p /tmp/mock-systemctl /tmp/mockbin /run/lock "$INSTALL_DIR" /etc/lumora-agent-test "$DATA_DIR"

cat > "$CONFIG_FILE" <<'CONFIG'
{"DataPath":"/var/lib/lumora-agent-test"}
CONFIG
chown root:root "$CONFIG_FILE"
chmod 600 "$CONFIG_FILE"
chown lumora-agent-test:lumora-agent-test "$DATA_DIR"

cat > "$INSTALL_DIR/lumora-agent" <<'OLD'
#!/usr/bin/env bash
[[ "${1:-}" == version ]] && { echo 0.2.2; exit 0; }
exit 64
OLD
chmod 755 "$INSTALL_DIR/lumora-agent"
chown root:root "$INSTALL_DIR/lumora-agent"

cat > /home/lumora-gameops/lumora-agent-candidate <<'CANDIDATE'
#!/usr/bin/env bash
[[ "${1:-}" == version ]] && { echo 0.2.5; exit 0; }
exit 64
CANDIDATE
chmod 700 /home/lumora-gameops/lumora-agent-candidate
chown lumora-gameops:lumora-gameops /home/lumora-gameops/lumora-agent-candidate

cat > /tmp/mockbin/systemctl <<'SYSTEMCTL'
#!/usr/bin/env bash
set -euo pipefail
state=/tmp/mock-systemctl/active
case "${1:-}" in
  show)
    case "${3:-}" in
      ExecStart) echo '/opt/lumora-agent-test/lumora-agent --config /etc/lumora-agent-test/agent.json' ;;
      User) echo lumora-agent-test ;;
      ActiveState) cat "$state" ;;
      *) exit 2 ;;
    esac ;;
  stop)
    echo inactive > "$state"
    rm -f /var/lib/lumora-agent-test/agent-connected-version ;;
  start)
    echo active > "$state"
    version=$(/opt/lumora-agent-test/lumora-agent version)
    if [[ "${MOCK_FAIL_CANDIDATE:-0}" != 1 || "$version" != 0.2.5 ]]; then
      echo "$version" > /var/lib/lumora-agent-test/agent-connected-version
    fi ;;
  is-active)
    [[ "$(cat "$state")" == active ]] ;;
  *) exit 2 ;;
esac
SYSTEMCTL

# Avoid waiting 60 seconds in the simulated failed-health-check branch.
cat > /tmp/mockbin/sleep <<'SLEEP'
#!/usr/bin/env bash
exit 0
SLEEP
chmod 755 /tmp/mockbin/systemctl /tmp/mockbin/sleep
export PATH="/tmp/mockbin:$PATH"
echo active > /tmp/mock-systemctl/active
echo 0.2.2 > "$HEALTH_FILE"

candidate_hash=$(sha256sum /home/lumora-gameops/lumora-agent-candidate | cut -d' ' -f1)
case "$MODE" in
  success)
    SUDO_USER=lumora-gameops "$UPDATER" --binary /home/lumora-gameops/lumora-agent-candidate --sha256 "$candidate_hash" --version 0.2.5
    [[ "$("$INSTALL_DIR/lumora-agent" version)" == 0.2.5 ]]
    [[ "$("$STATE_DIR/lumora-agent.previous" version)" == 0.2.2 ]]
    [[ "$(cat "$HEALTH_FILE")" == 0.2.5 ]]
    echo 'success: candidate installed, backup kept, new heartbeat confirmed' ;;
  bad-hash)
    if SUDO_USER=lumora-gameops "$UPDATER" --binary /home/lumora-gameops/lumora-agent-candidate --sha256 "$(printf '0%.0s' {1..64})" --version 0.2.5; then
      echo 'failure: mismatched checksum was accepted' >&2; exit 1
    fi
    [[ "$("$INSTALL_DIR/lumora-agent" version)" == 0.2.2 ]]
    [[ "$(cat "$HEALTH_FILE")" == 0.2.2 ]]
    [[ ! -e "$STATE_DIR/lumora-agent.previous" ]]
    echo 'bad-hash: candidate rejected before service replacement' ;;
  rollback)
    if MOCK_FAIL_CANDIDATE=1 SUDO_USER=lumora-gameops "$UPDATER" --binary /home/lumora-gameops/lumora-agent-candidate --sha256 "$candidate_hash" --version 0.2.5; then
      echo 'failure: non-connecting candidate was accepted' >&2; exit 1
    fi
    [[ "$("$INSTALL_DIR/lumora-agent" version)" == 0.2.2 ]]
    [[ "$("$STATE_DIR/lumora-agent.previous" version)" == 0.2.2 ]]
    [[ "$(cat "$HEALTH_FILE")" == 0.2.2 ]]
    echo 'rollback: failed health check restored old binary and heartbeat' ;;
esac
