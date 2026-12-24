"""Reject an incomplete or altered Lumora Agent asset set before release creation."""
import json
from pathlib import Path
import sys

from release_artifacts import committed_inputs, exact_files, verify_receipt, verify_sums

PACKAGES = {"lumora-agent-linux-x64.tar.gz", "lumora-agent-linux-arm64.tar.gz", "lumora-agent-win-x64.zip"}
ATTESTATIONS = {name + ".attestation.jsonl" for name in PACKAGES}
RECEIPT = "release-revisions.json"


def main(artifacts, source):
    exact_files(artifacts, PACKAGES | ATTESTATIONS | {RECEIPT, "checksums.txt"})
    verify_receipt(artifacts / RECEIPT, committed_inputs(source), "gameserver-agent")
    verify_sums(artifacts, PACKAGES)
    for name in ATTESTATIONS:
        with (artifacts / name).open(encoding="utf-8") as bundle:
            records = [json.loads(line) for line in bundle if line.strip()]
        if not records or not all(isinstance(record, dict) and record for record in records):
            raise ValueError("Invalid exported attestation bundle")


if __name__ == "__main__":
    try:
        main(Path(sys.argv[1]), Path(sys.argv[2]))
    except (KeyError, ValueError, OSError) as error:
        sys.exit(f"Release artifacts rejected: {error}")
