"""Shared release artifact and source-receipt checks (stdlib only)."""
import hashlib
import json
import os
from pathlib import Path
import struct

from release_pin import read_committed_lock, repository, require


def digest(path):
    with path.open("rb") as artifact:
        return hashlib.file_digest(artifact, "sha256").hexdigest()


def committed_inputs(source):
    require(os.environ.get("GITHUB_REF_TYPE") == "tag", "Expected the original tag event")
    tag = os.environ["GITHUB_REF_NAME"]
    own_repository = os.environ["GITHUB_REPOSITORY"]
    require(repository(own_repository), "Invalid repository in event")
    revision, lock = read_committed_lock(source, tag, os.environ["GITHUB_SHA"])
    return {"schema_version": 1, "tag": tag, "source_revision": revision, "source_repository": own_repository,
            **{key: lock[key] for key in ("version", "auth_repository", "auth_revision", "dotnet_sdk")}}


def exact_files(directory, expected):
    entries = list(directory.iterdir())
    require({entry.name for entry in entries} == expected, "Missing or unexpected release artifacts")
    require(all(not p.is_symlink() and p.is_file() and p.stat().st_size > 0 for p in entries),
            "All release artifacts must be nonempty regular files")


def verify_receipt(path, expected, kind):
    receipt = json.loads(path.read_text(encoding="utf-8"))
    require(isinstance(receipt, dict) and type(receipt.get("schema_version")) is int
            and receipt == {**expected, "kind": kind},
            "Packaging receipt disagrees with the checked-out tag, release lock, or expected job")


def verify_sums(directory, expected):
    rows = [line.split("  ", 1) for line in (directory / "checksums.txt").read_text(encoding="ascii").splitlines()]
    require(all(len(row) == 2 for row in rows)
            and len(rows) == len(expected) and {row[1] for row in rows} == expected,
            "Checksum manifest does not list exactly the expected packages")
    require(all(digest(directory / name) == sha for sha, name in rows),
            "A release package does not match its build checksum")


def verify_pe(installer):
    with installer.open("rb") as binary:
        dos = binary.read(64)
        require(len(dos) == 64 and dos.startswith(b"MZ"), "Invalid Windows installer DOS header")
        offset, = struct.unpack_from("<I", dos, 60)
        require(64 <= offset <= installer.stat().st_size - 26, "Invalid Windows installer PE offset")
        binary.seek(offset)
        pe = binary.read(26)
        require(pe[:4] == b"PE\x00\x00", "Invalid Windows installer PE signature")
        machine, sections = struct.unpack_from("<HH", pe, 4)
        optional_size, = struct.unpack_from("<H", pe, 20)
        optional_magic, = struct.unpack_from("<H", pe, 24)
        require((machine, optional_magic) in ((0x14c, 0x10b), (0x8664, 0x20b)) and sections > 0
                and optional_size >= 2 and offset + 24 + optional_size + sections * 40 <= installer.stat().st_size,
                "Invalid Windows installer COFF header")
