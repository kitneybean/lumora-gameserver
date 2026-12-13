# Updating the isolated test agent

`update-test-agent.sh` is a one-off root command for loading an unpublished Linux candidate into `lumora-agent-test.service`. It is intentionally separate from the stable agent release updater. The script validates the target systemd unit, service user, protected config, dedicated data directory, candidate owner, SHA-256, and version. It accepts only a newer version, backs up the current binary, and waits for the candidate to reconnect with its reported version. If that check fails, it restores the previous binary and restarts the test service.

Build a single-file Linux candidate from the repository root:

```sh
dotnet publish src/Lumora.Agent/Lumora.Agent.csproj -c Release -r linux-x64 --self-contained \
  -p:PublishSingleFile=true -p:Version=0.2.3 -p:DebugType=none -o publish/test-agent
```

Copy `publish/test-agent/lumora-agent` and `deploy/update-test-agent.sh` to a non-root user's home directory on the game host. From an administrator account with `sudo`, run:

```sh
sha256sum ~/lumora-agent
sudo bash ~/update-test-agent.sh --binary ~/lumora-agent --sha256 <SHA256> --version 0.2.3
```

This restarts only `lumora-agent-test.service`. Do not use this script for `lumora-agent.service`, production servers, or a public release. A public release/tag still requires the owner's separate approval.
