#!/usr/bin/env bash
# Fail closed when committed HEAD contains high-confidence credential literals.
#
# This is intentionally a narrow static check. It reads only committed Git
# blobs, never deployment secrets or mutable worktree/index bytes, prints no
# matching content, calls no provider, and attempts no rotation.
set -Eeuo pipefail

if [[ "$#" -gt 1 ]]; then
  echo "Usage: $0 [repository-root]" >&2
  exit 2
fi

repo_root="${1:-.}"
repo_root="$(git -C "$repo_root" rev-parse --show-toplevel)"

python3 - "$repo_root" <<'PY'
import os
import re
import subprocess
import sys
from pathlib import Path

repo_root = Path(sys.argv[1]).resolve()
git_env = {**os.environ, "GIT_NO_REPLACE_OBJECTS": "1"}


def fail_closed(message: str) -> None:
    print(message, file=sys.stderr)
    raise SystemExit(2)


try:
    tree = subprocess.run(
        ["git", "-C", str(repo_root), "ls-tree", "-r", "-z", "--full-tree", "HEAD"],
        check=True,
        env=git_env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    ).stdout
except (OSError, subprocess.CalledProcessError):
    fail_closed("Secret-hygiene audit could not enumerate committed HEAD; refusing to report a pass.")

entries = []
for record in tree.split(b"\0"):
    if not record:
        continue
    try:
        metadata, raw_path = record.split(b"\t", 1)
        mode, object_type, oid = metadata.split()
    except ValueError:
        fail_closed("Secret-hygiene audit could not parse committed HEAD; refusing to report a pass.")
    if object_type == b"blob":
        entries.append((raw_path, oid))

if not entries:
    fail_closed("Secret-hygiene audit found no committed file content in HEAD; refusing to report a pass.")

object_ids = b"".join(oid + b"\n" for _, oid in entries)
try:
    batch = subprocess.run(
        ["git", "-C", str(repo_root), "cat-file", "--batch"],
        input=object_ids,
        check=True,
        env=git_env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    ).stdout
except (OSError, subprocess.CalledProcessError):
    fail_closed("Secret-hygiene audit could not read committed HEAD blobs; refusing to report a pass.")

patterns = [
    ("private_key_block", re.compile(r"BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY")),
    ("openai_key", re.compile(r"\b" + "sk" + r"-[A-Za-z0-9_-]{20,}")),
    ("github_token", re.compile(r"\b" + "gh" + r"[pousr]_[A-Za-z0-9_]{20,}")),
    ("aws_access_key", re.compile(r"\b" + "AKIA" + r"[0-9A-Z]{16}\b")),
    ("slack_token", re.compile(r"\b" + "xo" + "x[baprs]-[0-9A-Za-z-]{20,}")),
    ("google_api_key", re.compile(r"\b" + "AI" + "za" + r"[A-Za-z0-9_-]{30,}")),
    ("sendgrid_key", re.compile(r"\b" + "SG" + r"\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}")),
]

findings = 0
offset = 0
for raw_path, oid in entries:
    header_end = batch.find(b"\n", offset)
    if header_end < 0:
        fail_closed("Secret-hygiene audit received incomplete committed blob data; refusing to report a pass.")
    header = batch[offset:header_end].split()
    if len(header) != 3 or header[0] != oid or header[1] != b"blob":
        fail_closed("Secret-hygiene audit received an unexpected committed blob; refusing to report a pass.")
    try:
        size = int(header[2])
    except ValueError:
        fail_closed("Secret-hygiene audit received an invalid committed blob size; refusing to report a pass.")
    content_start = header_end + 1
    content_end = content_start + size
    if content_end >= len(batch) or batch[content_end:content_end + 1] != b"\n":
        fail_closed("Secret-hygiene audit received truncated committed blob data; refusing to report a pass.")
    content = batch[content_start:content_end]
    offset = content_end + 1

    relative = os.fsdecode(raw_path)
    safe_path = "".join(
        character if character.isprintable() and character not in "\r\n\t" else f"\\x{ord(character):02x}"
        for character in relative
    )
    text = content.decode("utf-8", errors="ignore")
    for line_number, line in enumerate(text.splitlines(), 1):
        for name, pattern in patterns:
            if pattern.search(line):
                print(
                    f"high-confidence credential pattern detected: {safe_path}:{line_number} ({name})",
                    file=sys.stderr,
                )
                findings += 1

if offset != len(batch):
    fail_closed("Secret-hygiene audit received trailing committed blob data; refusing to report a pass.")
if findings:
    print(
        f"Secret-hygiene audit failed: {findings} finding(s) in committed HEAD. Matching content was not printed.",
        file=sys.stderr,
    )
    raise SystemExit(1)
print(f"Secret-hygiene audit passed: {len(entries)} committed file(s) checked.")
PY
