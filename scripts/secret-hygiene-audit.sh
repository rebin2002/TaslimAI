#!/usr/bin/env bash
# Fail closed when committed HEAD contains high-confidence credential literals.
#
# This is intentionally a narrow static check. It reads only committed Git
# blobs, scans both content and filename bytes without lossy decoding, prints no
# matching content or raw filename, calls no provider, and attempts no rotation.
set -Eeuo pipefail

if [[ "$#" -gt 1 ]]; then
  echo "Usage: secret-hygiene-audit.sh [repository-root]" >&2
  exit 2
fi

is_git_routing_variable() {
  case "$1" in
    GIT_DIR|GIT_WORK_TREE|GIT_COMMON_DIR|GIT_OBJECT_DIRECTORY|GIT_OBJECT_DIRECTORY_RELATIVE|GIT_ALTERNATE_OBJECT_DIRECTORIES|GIT_INDEX_FILE|GIT_NAMESPACE|GIT_SHALLOW_FILE|GIT_GRAFT_FILE|GIT_QUARANTINE_PATH|GIT_REPLACE_REF_BASE|GIT_CEILING_DIRECTORIES|GIT_DISCOVERY_ACROSS_FILESYSTEM|GIT_PREFIX|GIT_CONFIG|GIT_CONFIG_*)
      return 0
      ;;
    *)
      return 1
      ;;
  esac
}

# Git routing and config overrides must be rejected before even resolving the
# supplied repository root; values are never included in the diagnostic.
while IFS= read -r git_variable; do
  if is_git_routing_variable "$git_variable"; then
    printf 'Secret-hygiene audit refuses Git routing override: %s is set.\n' "$git_variable" >&2
    exit 2
  fi
done < <(compgen -e)

repo_root="${1:-.}"
if ! repo_root="$(git -C "$repo_root" rev-parse --show-toplevel 2>/dev/null)"; then
  echo "Secret-hygiene audit could not resolve the supplied repository; refusing to report a pass." >&2
  exit 2
fi

python3 - "$repo_root" <<'PY'
import os
import re
import subprocess
import sys
from pathlib import Path

ROUTING_VARIABLES = {
    "GIT_DIR",
    "GIT_WORK_TREE",
    "GIT_COMMON_DIR",
    "GIT_OBJECT_DIRECTORY",
    "GIT_OBJECT_DIRECTORY_RELATIVE",
    "GIT_ALTERNATE_OBJECT_DIRECTORIES",
    "GIT_INDEX_FILE",
    "GIT_NAMESPACE",
    "GIT_SHALLOW_FILE",
    "GIT_GRAFT_FILE",
    "GIT_QUARANTINE_PATH",
    "GIT_REPLACE_REF_BASE",
    "GIT_CEILING_DIRECTORIES",
    "GIT_DISCOVERY_ACROSS_FILESYSTEM",
    "GIT_PREFIX",
}


def is_git_routing_variable(name: str) -> bool:
    return name in ROUTING_VARIABLES or name == "GIT_CONFIG" or name.startswith("GIT_CONFIG_")


repo_root = Path(sys.argv[1]).resolve()
git_env = {key: value for key, value in os.environ.items() if not is_git_routing_variable(key)}
git_env["GIT_NO_REPLACE_OBJECTS"] = "1"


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

pattern_sources = [
    ("private_key_block", r"BEGIN (?:RSA |EC |OPENSSH |DSA )?PRIVATE KEY"),
    ("openai_key", r"\b" + "sk" + r"-[A-Za-z0-9_-]{20,}"),
    ("github_token", r"\b" + "gh" + r"[pousr]_[A-Za-z0-9_]{20,}"),
    ("aws_access_key", r"\b" + "AKIA" + r"[0-9A-Z]{16}\b"),
    ("slack_token", r"\b" + "xo" + "x[baprs]-[0-9A-Za-z-]{20,}"),
    ("google_api_key", r"\b" + "AI" + "za" + r"[A-Za-z0-9_-]{30,}"),
    ("sendgrid_key", r"\b" + "SG" + r"\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}"),
]
patterns = [(name, re.compile(expression.encode("ascii"))) for name, expression in pattern_sources]

# The selected byte lane carries the ASCII code point in UTF-16/32. Every other
# byte in the matched code units must be NUL, so unrelated binary data is not
# treated as a wide-text signature merely because one lane happens to match.
wide_layouts = (
    (2, 0, (1,)),
    (2, 1, (0,)),
    (4, 0, (1, 2, 3)),
    (4, 3, (0, 1, 2)),
)


def has_nul_padding(data: bytes, start: int, end: int, stride: int, padding_lanes: tuple[int, ...]) -> bool:
    if start >= end:
        return False
    for code_unit in range(start, end):
        base = code_unit * stride
        if any(base + lane >= len(data) or data[base + lane] != 0 for lane in padding_lanes):
            return False
    return True


def scan_bytes(data: bytes, file_ordinal: int, location_type: str, findings: set) -> None:
    streams = [(data, None)]
    if location_type == "content":
        for stride, lane, padding_lanes in wide_layouts:
            streams.append((data[lane::stride], (stride, padding_lanes)))

    for stream, layout in streams:
        for name, pattern in patterns:
            for match in pattern.finditer(stream):
                if layout is not None:
                    stride, padding_lanes = layout
                    if not has_nul_padding(data, match.start(), match.end(), stride, padding_lanes):
                        continue
                line_number = None if location_type == "filename" else stream.count(b"\n", 0, match.start()) + 1
                findings.add((file_ordinal, location_type, line_number, name))


findings = set()
offset = 0
for file_ordinal, (raw_path, oid) in enumerate(entries, 1):
    # Git paths cannot contain NUL, so their supported ASCII signatures are
    # scanned directly as bytes; no path is decoded or rendered in a finding.
    scan_bytes(raw_path, file_ordinal, "filename", findings)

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
    scan_bytes(content, file_ordinal, "content", findings)

if offset != len(batch):
    fail_closed("Secret-hygiene audit received trailing committed blob data; refusing to report a pass.")

if findings:
    for file_ordinal, location_type, line_number, name in sorted(findings):
        if location_type == "filename":
            location = "filename"
        else:
            location = f"content line {line_number}"
        print(
            f"high-confidence credential pattern detected: committed file #{file_ordinal:06d} ({location}) ({name})",
            file=sys.stderr,
        )
    print(
        f"Secret-hygiene audit failed: {len(findings)} finding(s) in committed HEAD. Matching content and raw filenames were not printed.",
        file=sys.stderr,
    )
    raise SystemExit(1)

print(f"Secret-hygiene audit passed: {len(entries)} committed file(s) checked.")
PY
