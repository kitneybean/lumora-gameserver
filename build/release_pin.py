"""Fail-closed source pin for a stable, tag-triggered Lumora release (stdlib only)."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys

SHA = re.compile(r"[0-9a-f]{40}")
VERSION = re.compile(r"(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})")
REPOSITORY = re.compile(r"[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+")
LOCK_KEYS = {"schema_version", "version", "auth_repository", "auth_revision", "dotnet_sdk"}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def version_for(tag):
    version = tag[1:] if tag.startswith("v") else ""
    require(VERSION.fullmatch(version) and all(int(part) <= 65534 for part in version.split(".")),
            "Expected a stable vMAJOR.MINOR.PATCH tag with components from 0 to 65534")
    return version


def repository(value):
    return (isinstance(value, str) and REPOSITORY.fullmatch(value)
            and all(part not in (".", "..") for part in value.split("/")))


def git(root, *arguments):
    return subprocess.check_output(["git", "--no-optional-locks", "-C", str(root), *arguments],
                                   text=True, encoding="utf-8", stderr=subprocess.PIPE).strip()


def require_checkout(root):
    require(Path(git(root, "rev-parse", "--show-toplevel")).resolve() == root.resolve(),
            f"Unexpected checkout root: {root.name}")
    require(not git(root, "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none"),
            f"Checkout is not clean: {root.name}")
    return git(root, "rev-parse", "--verify", "HEAD^{commit}")


def read_committed_lock(source, tag, event_sha):
    require(SHA.fullmatch(event_sha), "Expected the full commit from the tag event")
    head = require_checkout(source)
    require(head == git(source, "rev-parse", "--verify", f"{event_sha}^{{commit}}"),
            "Release source checkout does not match the tag event commit")

    version = version_for(tag)
    pin = json.loads(git(source, "show", "HEAD:build/release-lock.json"))
    require(isinstance(pin, dict) and set(pin) == LOCK_KEYS and type(pin["schema_version"]) is int
            and pin["schema_version"] == 1, "Unsupported release lock schema")
    require(pin["version"] == version, "Release lock version is unset or does not match the tag")
    require(repository(pin["auth_repository"]), "Expected an explicit owner/repository for Auth")
    require(isinstance(pin["auth_revision"], str) and SHA.fullmatch(pin["auth_revision"])
            and pin["auth_revision"] != "0" * 40, "Expected an explicit full lowercase Auth commit")
    require(isinstance(pin["dotnet_sdk"], str) and re.fullmatch(r"10\.0\.[0-9]{3}", pin["dotnet_sdk"]),
            "Expected an exact supported .NET 10 SDK version")
    return head, pin


def verify_auth(auth, pin):
    require(require_checkout(auth) == pin["auth_revision"], "Checked-out Auth revision does not match the lock")
    origin = git(auth, "remote", "get-url", "origin").removesuffix(".git")
    require(origin.casefold() == f"https://github.com/{pin['auth_repository']}".casefold(),
            "Checked-out Auth repository does not match the lock")
    for project in ("Lumora.Contracts", "Lumora.Shared"):
        require((auth / "src" / project / f"{project}.csproj").is_file(),
                f"Pinned Auth checkout is missing {project}")


def github_value(name):
    value = os.environ.get(name, "")
    require(bool(value), f"Missing {name}")
    return value


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("stage", choices=("read", "verify"))
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--auth", type=Path)
    parser.add_argument("--select-sdk", action="store_true")
    parser.add_argument("--receipt", type=Path)
    parser.add_argument("--kind", choices=("launcher-archives", "launcher-windows-installer", "gameserver-agent"))
    args = parser.parse_args()

    require(github_value("GITHUB_REF_TYPE") == "tag", "Release pin verification is only for tag builds")
    tag = github_value("GITHUB_REF_NAME")
    source_repository = github_value("GITHUB_REPOSITORY")
    require(repository(source_repository), "Invalid repository in event")
    revision, pin = read_committed_lock(args.source, tag, github_value("GITHUB_SHA"))
    if args.stage == "read":
        if args.select_sdk:
            # Place selection above both siblings, not in either committed checkout.
            # Never overwrite a workspace owner's existing settings.
            global_json = args.source.resolve().parent / "global.json"
            with global_json.open("x", encoding="utf-8", newline="\n") as config:
                json.dump({"sdk": {"version": pin["dotnet_sdk"], "rollForward": "disable"}}, config)
                config.write("\n")
        with Path(github_value("GITHUB_OUTPUT")).open("a", encoding="utf-8") as output:
            for key in ("version", "auth_repository", "auth_revision", "dotnet_sdk"):
                output.write(f"{key}={pin[key]}\n")
        return

    require(args.auth is not None and args.receipt is not None and args.kind is not None,
            "Verification requires the Auth checkout, target kind and receipt path")
    verify_auth(args.auth, pin)
    dotnet_sdk = subprocess.check_output(["dotnet", "--version"], cwd=args.source, text=True).strip()
    require(dotnet_sdk == pin["dotnet_sdk"], "The selected .NET SDK does not match the lock")
    record = {"schema_version": 1, "tag": tag, "version": pin["version"], "kind": args.kind,
              "source_repository": source_repository, "source_revision": revision,
              "auth_repository": pin["auth_repository"], "auth_revision": pin["auth_revision"],
              "dotnet_sdk": dotnet_sdk}
    with args.receipt.open("x", encoding="utf-8", newline="\n") as output:
        json.dump(record, output, indent=2, sort_keys=True)
        output.write("\n")
    print(f"Verified source {revision} / Auth {pin['auth_revision']} for {tag}; .NET SDK {dotnet_sdk}")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, subprocess.CalledProcessError) as error:
        sys.exit(f"Release pin rejected: {error}")
