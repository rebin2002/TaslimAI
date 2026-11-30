#!/usr/bin/env bash
set -Eeuo pipefail

# Keep fixture setup bound to this checkout even when the test runner exports
# Git routing/config variables; the scanner-specific override cases are set
# explicitly near the end of this test.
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
while IFS= read -r git_variable; do
  if is_git_routing_variable "$git_variable"; then
    unset "$git_variable"
  fi
done < <(compgen -e)

readonly repo_root="$(git rev-parse --show-toplevel)"
readonly script="$repo_root/scripts/secret-hygiene-audit.sh"
readonly temp_dir="$(mktemp -d)"
trap 'rm -rf "$temp_dir"' EXIT

# The real-repository invocation reads committed HEAD blobs only; it never
# reads mutable worktree or index contents and never prints matching values.
bash "$script" "$repo_root"

init_fixture_repo() {
  local directory="$1"
  mkdir -p "$directory"
  git -C "$directory" init -q
  git -C "$directory" config user.email test@example.invalid
  git -C "$directory" config user.name SecretHygieneTest
}

fixture_repo="$temp_dir/fixture-repo"
init_fixture_repo "$fixture_repo"
printf 'SAFE_VALUE=clean\n' > "$fixture_repo/fixture.env"
# Invalid UTF-8 and NUL bytes in a normal binary asset must not make text
# decoding fail or cause legitimate committed assets to be rejected.
printf '\211PNG\r\n\032\n\000\377\200\376\000' > "$fixture_repo/legitimate-binary.asset"
git -C "$fixture_repo" add -- fixture.env legitimate-binary.asset
git -C "$fixture_repo" commit -q -m 'clean fixture with binary asset'
if output="$(bash "$script" "$fixture_repo" 2>&1)"; then
  :
else
  echo "A clean committed binary asset must remain scannable." >&2
  exit 1
fi

secret_prefix="sk"
secret_separator="-"
secret_suffix="$(printf 'A%.0s' {1..24})"
secret_value="${secret_prefix}${secret_separator}${secret_suffix}"
printf 'OPENAI_KEY=%s%s%s\n' "$secret_prefix" "$secret_separator" "$secret_suffix" > "$fixture_repo/fixture.env"

# Uncommitted and staged working-tree bytes are not a provenance source.
if output="$(bash "$script" "$fixture_repo" 2>&1)"; then
  :
else
  echo "Uncommitted working-tree bytes must not change the committed scan result." >&2
  exit 1
fi
if [[ "$output" == *"$secret_suffix"* || "$output" == *"$secret_value"* ]]; then
  echo "The audit must not print matching credential content." >&2
  exit 1
fi
git -C "$fixture_repo" add -- fixture.env
if output="$(bash "$script" "$fixture_repo" 2>&1)"; then
  :
else
  echo "Staged but uncommitted bytes must not change the committed scan result." >&2
  exit 1
fi
if [[ "$output" == *"$secret_suffix"* || "$output" == *"$secret_value"* ]]; then
  echo "The audit must not print matching credential content." >&2
  exit 1
fi

# The synthetic pattern is rejected only after it becomes committed, without
# disclosing the filename or matched value.
git -C "$fixture_repo" commit -q -m 'synthetic committed fixture'
if output="$(bash "$script" "$fixture_repo" 2>&1)"; then
  echo "A high-confidence pattern in committed HEAD must fail the audit." >&2
  exit 1
fi
if [[ "$output" != *"(content line 1) (openai_key)"* ]]; then
  echo "The audit must identify the content location and pattern type." >&2
  exit 1
fi
if [[ "$output" == *"fixture.env"* || "$output" == *"$secret_suffix"* || "$output" == *"$secret_value"* ]]; then
  echo "The audit must not print raw filenames or matching credential content." >&2
  exit 1
fi

# The same synthetic supported signature is committed in all four wide-byte
# encodings, with and without BOMs (the latter are NUL-interleaved controls).
encoded_repo="$temp_dir/encoded-repo"
init_fixture_repo "$encoded_repo"
python3 - "$encoded_repo" <<'PY'
import codecs
import sys
from pathlib import Path

root = Path(sys.argv[1])
value = "sk" + "-" + "A" * 24
payload = f"OPENAI_KEY={value}\n"
variants = {
    "utf16-le-bom.asset": codecs.BOM_UTF16_LE + payload.encode("utf-16-le"),
    "utf16-be-bom.asset": codecs.BOM_UTF16_BE + payload.encode("utf-16-be"),
    "utf32-le-bom.asset": codecs.BOM_UTF32_LE + payload.encode("utf-32-le"),
    "utf32-be-bom.asset": codecs.BOM_UTF32_BE + payload.encode("utf-32-be"),
    "utf16-le-nul.asset": payload.encode("utf-16-le"),
    "utf16-be-nul.asset": payload.encode("utf-16-be"),
    "utf32-le-nul.asset": payload.encode("utf-32-le"),
    "utf32-be-nul.asset": payload.encode("utf-32-be"),
}
for name, content in variants.items():
    (root / name).write_bytes(content)
PY
git -C "$encoded_repo" add -- .
git -C "$encoded_repo" commit -q -m 'synthetic wide-encoding controls'
if encoded_output="$(bash "$script" "$encoded_repo" 2>&1)"; then
  echo "Supported wide-encoded signatures must fail the audit." >&2
  exit 1
fi
encoded_hits="$(printf '%s\n' "$encoded_output" | grep -Ec 'committed file #[0-9]+ \(content line 1\) \(openai_key\)' || true)"
if [[ "$encoded_hits" -ne 8 ]]; then
  echo "The audit must detect all eight BOM and NUL-interleaved encoding controls." >&2
  exit 1
fi
for encoded_name in utf16-le-bom.asset utf16-be-bom.asset utf32-le-bom.asset utf32-be-bom.asset utf16-le-nul.asset utf16-be-nul.asset utf32-le-nul.asset utf32-be-nul.asset; do
  if [[ "$encoded_output" == *"$encoded_name"* ]]; then
    echo "The audit must not print a raw filename." >&2
    exit 1
  fi
done
if [[ "$encoded_output" == *"$secret_suffix"* || "$encoded_output" == *"$secret_value"* ]]; then
  echo "The audit must not print matching credential content." >&2
  exit 1
fi

# Committed filenames are scanned too, but only an opaque ordinal and location
# type may be emitted when a match is found.
filename_repo="$temp_dir/filename-repo"
init_fixture_repo "$filename_repo"
filename="${secret_prefix}${secret_separator}${secret_suffix}.asset"
printf 'ordinary safe content\n' > "$filename_repo/$filename"
git -C "$filename_repo" add -- "$filename"
git -C "$filename_repo" commit -q -m 'synthetic filename control'
if filename_output="$(bash "$script" "$filename_repo" 2>&1)"; then
  echo "A high-confidence pattern in a committed filename must fail the audit." >&2
  exit 1
fi
if [[ "$filename_output" != *"(filename) (openai_key)"* ]]; then
  echo "The audit must identify filename findings by location type." >&2
  exit 1
fi
if [[ "$filename_output" == *"$filename"* || "$filename_output" == *"$secret_suffix"* || "$filename_output" == *"$secret_value"* ]]; then
  echo "The audit must not print raw filenames or matching credential content." >&2
  exit 1
fi

# Redirected clean repositories must never replace the repository argument.
redirected_repo="$temp_dir/redirected-repo"
init_fixture_repo "$redirected_repo"
printf 'safe redirected content\n' > "$redirected_repo/safe.txt"
git -C "$redirected_repo" add -- safe.txt
git -C "$redirected_repo" commit -q -m 'redirect target control'
for git_variable in \
  GIT_DIR GIT_WORK_TREE GIT_COMMON_DIR GIT_OBJECT_DIRECTORY \
  GIT_OBJECT_DIRECTORY_RELATIVE GIT_ALTERNATE_OBJECT_DIRECTORIES GIT_INDEX_FILE \
  GIT_NAMESPACE GIT_SHALLOW_FILE GIT_GRAFT_FILE GIT_QUARANTINE_PATH \
  GIT_REPLACE_REF_BASE GIT_CEILING_DIRECTORIES GIT_DISCOVERY_ACROSS_FILESYSTEM \
  GIT_PREFIX GIT_CONFIG GIT_CONFIG_PARAMETERS GIT_CONFIG_COUNT GIT_CONFIG_GLOBAL \
  GIT_CONFIG_SYSTEM; do
  case "$git_variable" in
    GIT_NAMESPACE) routing_value='synthetic-namespace' ;;
    GIT_OBJECT_DIRECTORY_RELATIVE) routing_value='objects' ;;
    GIT_CONFIG_COUNT) routing_value='1' ;;
    GIT_CONFIG_PARAMETERS) routing_value="'core.worktree=$redirected_repo'" ;;
    GIT_CONFIG_GLOBAL|GIT_CONFIG_SYSTEM|GIT_CONFIG) routing_value="$redirected_repo/.git/config" ;;
    GIT_CEILING_DIRECTORIES|GIT_PREFIX|GIT_SHALLOW_FILE|GIT_GRAFT_FILE|GIT_INDEX_FILE|GIT_QUARANTINE_PATH|GIT_REPLACE_REF_BASE) routing_value="$redirected_repo/.git/route-control" ;;
    *) routing_value="$redirected_repo/.git" ;;
  esac
  if routing_output="$(env "$git_variable=$routing_value" bash "$script" "$fixture_repo" 2>&1)"; then
    echo "A Git routing override must not produce a scanner result." >&2
    exit 1
  fi
  if [[ "$routing_output" != *"refuses Git routing override: $git_variable is set"* ]]; then
    echo "The audit must reject routing overrides before invoking Git." >&2
    exit 1
  fi
  if [[ "$routing_output" == *"$redirected_repo"* || "$routing_output" == *"$secret_suffix"* || "$routing_output" == *"$secret_value"* ]]; then
    echo "Routing-override diagnostics must not disclose paths or matching content." >&2
    exit 1
  fi
done
if routing_output="$(env GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=core.worktree GIT_CONFIG_VALUE_0="$redirected_repo" bash "$script" "$fixture_repo" 2>&1)"; then
  echo "Git indexed config routing overrides must not produce a scanner result." >&2
  exit 1
fi
if [[ "$routing_output" != *"refuses Git routing override:"* || "$routing_output" != *"GIT_CONFIG_"* ]]; then
  echo "The audit must reject indexed Git config overrides before invoking Git." >&2
  exit 1
fi
if [[ "$routing_output" == *"$redirected_repo"* || "$routing_output" == *"$secret_suffix"* || "$routing_output" == *"$secret_value"* ]]; then
  echo "Indexed config diagnostics must not disclose paths or matching content." >&2
  exit 1
fi

printf '%s\n' 'Secret hygiene audit tests passed.'
