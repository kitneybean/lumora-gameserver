# Updating the isolated test agent

`update-test-agent.sh` is a one-off root command for loading an unpublished Linux candidate into `lumora-agent-test.service`. It is intentionally separate from the stable agent release updater. The script validates the target systemd unit, service user, protected config, dedicated data directory, candidate owner, SHA-256, and version. It accepts only a newer version, backs up the current binary, and waits for the candidate to reconnect with its reported version. If that check fails, it restores the previous binary and restarts the test service.

Build a single-file Linux candidate from the repository root:

```sh
dotnet publish src/Lumora.Agent/Lumora.Agent.csproj -c Release -r linux-x64 --self-contained \
  -p:PublishSingleFile=true -p:Version=0.2.3 -p:DebugType=none -o publish/test-agent
```

Copy `publish/test-agent/lumora-agent` to the home directory of the non-root SSH account that will run the update. Copy `deploy/update-test-agent.sh` from a trusted checkout to an administrator-controlled location on the game host. Install the updater as root before running it; the script refuses to run from a user-writable location:

```sh
sudo install -o root -g root -m 0755 /path/from/trusted-checkout/deploy/update-test-agent.sh /usr/local/sbin/lumora-update-test-agent
sha256sum ~/lumora-agent
sudo /usr/local/sbin/lumora-update-test-agent --binary "$HOME/lumora-agent" --sha256 <SHA256> --version 0.2.3
```

The installed helper must remain root-owned and not writable by group or other users. The candidate must remain a regular file owned by a non-root account in that account's home; the helper copies it into a protected temporary directory and verifies its SHA-256 before use. This restarts only `lumora-agent-test.service`. Do not use this script for `lumora-agent.service`, production servers, or a public release. A public release/tag still requires the owner's separate approval.
