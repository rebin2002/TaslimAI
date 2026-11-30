#!/usr/bin/env bash
# Validate the production web container's terminal HTTP responses and private SSR cache fence.
#
# Authentication is hermetic and synthetic: a test-only Node preload responds to exactly
# /api/auth/me for one fixed smoke cookie and rejects every other fetch. No API, provider,
# credential, or production network call is made by these probes.
set -euo pipefail

image="${1:?usage: $0 IMAGE [PORT] [TIMEOUT_SECONDS]}"
port="${2:-3000}"
timeout_seconds="${3:-120}"
container_name="${CONTAINER_NAME:-taslim-web-release-smoke}"
smoke_cookie='taslim.auth=web-container-smoke-synthetic-session'
fence_mode="${WEB_SMOKE_FENCE_MODE:-compatible}"
fence_probe_path="${WEB_SMOKE_FENCE_PROBE_PATH:-/projects}"
enable_raw_path_probe="${WEB_SMOKE_ENABLE_RAW_PATH_PROBE:-0}"

case "$fence_mode" in
    compatible) ;;
    private-SSR-fence-required)
        if [[ "$fence_probe_path" != /* || "$fence_probe_path" =~ [[:space:]] ]]; then
            echo "Web container smoke fence probe path must be an absolute URL path." >&2
            exit 2
        fi
        ;;
    *)
        echo "Web smoke fence mode must be 'compatible' or 'private-SSR-fence-required'." >&2
        exit 2
        ;;
esac
if [[ "$enable_raw_path_probe" != "0" && "$enable_raw_path_probe" != "1" ]]; then
    echo "WEB_SMOKE_ENABLE_RAW_PATH_PROBE must be 0 or 1." >&2
    exit 2
fi

if ! [[ "$port" =~ ^[0-9]+$ ]] || (( port < 1 || port > 65535 )); then
    echo "Web container smoke port must be a valid TCP port." >&2
    exit 2
fi
if ! [[ "$timeout_seconds" =~ ^[0-9]+$ ]] || (( timeout_seconds < 1 )); then
    echo "Web container smoke timeout must be a positive number of seconds." >&2
    exit 2
fi

started=0
passed=0
tmp_dir="$(mktemp -d)"
auth_stub_dir="$(mktemp -d)"
chmod 755 "$auth_stub_dir"
cat > "$auth_stub_dir/auth-smoke.cjs" <<'JS'
// Test-only session authority for the built production container. This stub is
// mounted read-only and installed only in this disposable smoke container.
// It never opens a socket: every fetch except the exact auth probe fails closed.
const syntheticCookie = "taslim.auth=web-container-smoke-synthetic-session";

globalThis.fetch = async function smokeFetch(input, init = {}) {
  const requestUrl = new URL(typeof input === "string" || input instanceof URL ? input : input.url);
  if (requestUrl.pathname !== "/api/auth/me") {
    throw new Error(`web smoke blocked unexpected outbound fetch to ${requestUrl.pathname}`);
  }

  const suppliedHeaders = init.headers ?? (input instanceof Request ? input.headers : undefined);
  const headers = new Headers(suppliedHeaders);
  if (headers.get("cookie") !== syntheticCookie) {
    return Response.json({ error: "unauthorized" }, { status: 401 });
  }

  return Response.json({
    user: { id: "web-smoke-user", personalWorkspaceId: "web-smoke-workspace" },
    personalWorkspace: { id: "web-smoke-workspace", type: "Personal", role: "Owner" },
  }, { headers: { "Cache-Control": "no-store" } });
};
JS
chmod 644 "$auth_stub_dir/auth-smoke.cjs"
cleanup() {
    if (( started == 1 && passed == 0 )); then
        echo "Web container logs (smoke failed):" >&2
        docker logs "$container_name" >&2 || true
    fi
    if (( started == 1 )); then
        docker rm --force "$container_name" >/dev/null 2>&1 || true
    fi
    rm -rf "$tmp_dir" "$auth_stub_dir"
}
trap cleanup EXIT

docker rm --force "$container_name" >/dev/null 2>&1 || true
docker run --detach --publish "${port}:${port}" --name "$container_name" \
    --mount "type=bind,src=$auth_stub_dir,dst=/tmp/web-container-smoke-auth,readonly" \
    --env NODE_OPTIONS=--require=/tmp/web-container-smoke-auth/auth-smoke.cjs \
    --env NODE_ENV=production \
    --env PORT="$port" \
    --env HOSTNAME=0.0.0.0 \
    "$image" >/dev/null
started=1

validate_response() {
    local headers_file="$1"
    local body_file="$2"
    local observed_status="$3"
    local expected_status="$4"
    local label="$5"
    local expected_location="${6:-}"
    local expect_html="${7:-0}"
    local policy_mode="${8:-private}"
    python3 - "$headers_file" "$body_file" "$observed_status" "$expected_status" "$label" "$expected_location" "$expect_html" "$policy_mode" <<'PY'
import sys
from pathlib import Path

headers_path, body_path = map(Path, sys.argv[1:3])
observed_status, expected_status, label, expected_location, expect_html, policy_mode = sys.argv[3:]
# curl may record a redirect chain; the terminal response alone must satisfy the
# contract for the document/payload actually returned by the production image.
blocks: list[list[str]] = []
for line in headers_path.read_text(errors="replace").splitlines():
    if line.lower().startswith("http/"):
        blocks.append([])
    if blocks:
        blocks[-1].append(line)

if not blocks:
    raise SystemExit(f"{label}: no HTTP response block was captured; refusing to infer a safe response")

headers: dict[str, str] = {}
terminal_status = None
for position, line in enumerate(blocks[-1]):
    if position == 0:
        fields = line.split()
        if len(fields) < 2 or not fields[1].isdigit():
            raise SystemExit(f"{label}: terminal HTTP status line is not parseable: {line!r}")
        terminal_status = int(fields[1])
        continue
    if ":" not in line:
        continue
    name, value = line.split(":", 1)
    headers[name.lower()] = value.strip().lower()

if terminal_status != int(observed_status):
    raise SystemExit(f"{label}: curl observed status {observed_status}, but terminal header block says {terminal_status}")
if expected_status == "2xx/3xx":
    if not 200 <= terminal_status < 400:
        raise SystemExit(f"{label}: terminal HTTP status is {terminal_status}, expected a document or redirect")
elif terminal_status != int(expected_status):
    raise SystemExit(f"{label}: terminal HTTP status is {terminal_status}, expected {expected_status}")

if expect_html == "1":
    if "text/html" not in headers.get("content-type", ""):
        raise SystemExit(f"{label}: terminal response did not return an HTML content type")
    if headers.get("x-content-type-options") != "nosniff":
        raise SystemExit(f"{label}: terminal response is missing X-Content-Type-Options: nosniff")
    if headers.get("x-frame-options") != "deny":
        raise SystemExit(f"{label}: terminal response is missing X-Frame-Options: DENY")
    body = body_path.read_text(errors="replace")
    if not body.strip() or "<html" not in body.lower():
        raise SystemExit(f"{label}: terminal response did not return a non-empty HTML document")

cache_control = headers.get("cache-control", "")
directives = [directive.strip() for directive in cache_control.split(",") if directive.strip()]
directive_names = {directive.partition("=")[0].strip() for directive in directives}
robots = {directive.strip() for directive in headers.get("x-robots-tag", "").split(",") if directive.strip()}

def require_private_fence() -> None:
    required_directives = {"private", "no-cache", "no-store", "must-revalidate", "max-age=0"}
    missing_directives = sorted(required_directives.difference(directives))
    if missing_directives:
        raise SystemExit(f"{label}: Cache-Control is missing required directive(s): {', '.join(missing_directives)}")
    for directive in directives:
        name, separator, value = directive.partition("=")
        name = name.strip()
        value = value.strip()
        if name in {"public", "s-maxage"}:
            raise SystemExit(f"{label}: shared-cacheable Cache-Control directive is present: {directive}")
        if name == "max-age" and (not separator or value != "0"):
            raise SystemExit(f"{label}: Cache-Control max-age is not zero: {directive}")
    required_robots = {"noindex", "nofollow", "noarchive", "nosnippet"}
    missing_robots = sorted(required_robots.difference(robots))
    if missing_robots:
        raise SystemExit(f"{label}: X-Robots-Tag is missing directive(s): {', '.join(missing_robots)}")

if policy_mode == "private":
    require_private_fence()
elif policy_mode == "compatible":
    # The old-main posture remains green; if a response advertises no-store,
    # still reject contradictory shared or positive cache lifetimes.
    if "no-store" in directive_names:
        if "s-maxage" in directive_names or "public" in directive_names:
            raise SystemExit(f"{label}: shared-cacheable Cache-Control directive is present alongside no-store")
        for directive in directives:
            name, separator, value = directive.partition("=")
            if name.strip() == "max-age":
                try:
                    if not separator or int(value.strip()) > 0:
                        raise ValueError
                except ValueError:
                    raise SystemExit(f"{label}: Cache-Control max-age is not a non-positive integer")
        if "noindex" not in robots:
            raise SystemExit(f"{label}: X-Robots-Tag is missing noindex alongside no-store")
elif policy_mode == "public-form":
    if "noindex" in robots:
        raise SystemExit(f"{label}: public form unexpectedly received the private X-Robots-Tag fence")
elif policy_mode == "public":
    if "noindex" in robots:
        raise SystemExit(f"{label}: public control unexpectedly received the private X-Robots-Tag fence")
    if {"private", "no-store"}.intersection(directive_names):
        raise SystemExit(f"{label}: cacheable public document contains private/no-store Cache-Control directives")
    positive_lifetime = False
    for directive in directives:
        name, separator, value = directive.partition("=")
        if name.strip() in {"max-age", "s-maxage"} and separator:
            try:
                positive_lifetime = positive_lifetime or int(value.strip()) > 0
            except ValueError:
                pass
    if not positive_lifetime:
        raise SystemExit(f"{label}: public document is missing a positive max-age or s-maxage lifetime")
elif policy_mode == "asset":
    if "public" not in directive_names:
        raise SystemExit(f"{label}: static asset is missing a public Cache-Control directive")
    if {"private", "no-store"}.intersection(directive_names):
        raise SystemExit(f"{label}: static asset received private/no-store Cache-Control directives")
    if "noindex" in robots:
        raise SystemExit(f"{label}: static asset unexpectedly received the private X-Robots-Tag fence")
    positive_lifetime = False
    for directive in directives:
        name, separator, value = directive.partition("=")
        if name.strip() in {"max-age", "s-maxage"} and separator:
            try:
                positive_lifetime = positive_lifetime or int(value.strip()) > 0
            except ValueError:
                pass
    if not positive_lifetime:
        raise SystemExit(f"{label}: static asset is missing a positive max-age or s-maxage lifetime")
else:
    raise SystemExit(f"{label}: unknown cache policy mode {policy_mode!r}")

if expected_location and headers.get("location") != expected_location.lower():
    raise SystemExit(f"{label}: Location is {headers.get('location')!r}, expected {expected_location!r}")
PY
}

capture_response() {
    local name="$1"
    local request_path="$2"
    local cookie="${3:-}"
    local follow_redirects="${4:-0}"
    local preserve_raw_path="${5:-0}"
    local headers_file="$tmp_dir/$name.headers"
    local body_file="$tmp_dir/$name.body"
    local -a curl_args=(
        --silent --show-error
        --connect-timeout 3
        --max-time 15
        --dump-header "$headers_file"
        --output "$body_file"
        --write-out '%{http_code}'
    )
    if [[ "$follow_redirects" == "1" ]]; then
        curl_args+=(--location --max-redirs 5)
    fi
    if [[ "$preserve_raw_path" == "1" ]]; then
        # Essential: without --path-as-is curl normalizes dot segments before the
        # request leaves the runner, making this a client-URL test rather than an
        # ingress/matcher boundary proof.
        curl_args+=(--path-as-is)
    fi
    if [[ -n "$cookie" ]]; then
        curl_args+=(--header "Cookie: $cookie")
    fi
    CAPTURED_STATUS="$(curl "${curl_args[@]}" "http://127.0.0.1:${port}${request_path}" 2>/dev/null || true)"
    CAPTURED_HEADERS="$headers_file"
    CAPTURED_BODY="$body_file"
}

check_response() {
    local name="$1"
    local request_path="$2"
    local expected_status="$3"
    local cookie="${4:-}"
    local follow_redirects="${5:-0}"
    local preserve_raw_path="${6:-0}"
    local expected_location="${7:-}"
    local expect_html="${8:-0}"
    local policy_mode="${9:-private}"
    capture_response "$name" "$request_path" "$cookie" "$follow_redirects" "$preserve_raw_path"
    validate_response "$CAPTURED_HEADERS" "$CAPTURED_BODY" "$CAPTURED_STATUS" "$expected_status" "$name ($request_path)" "$expected_location" "$expect_html" "$policy_mode"
}

deadline=$((SECONDS + timeout_seconds))
while (( SECONDS < deadline )); do
    capture_response root "/" "" 1 0
    if [[ "$CAPTURED_STATUS" == "200" ]]; then
        root_policy_mode=compatible
        [[ "$fence_mode" == "private-SSR-fence-required" ]] && root_policy_mode=private
        validate_response "$CAPTURED_HEADERS" "$CAPTURED_BODY" "$CAPTURED_STATUS" 200 "web root" "" 1 "$root_policy_mode"
        break
    fi
    sleep 2
done
if [[ "${CAPTURED_STATUS:-}" != "200" ]]; then
    echo "Timed out waiting for the web container root document on port ${port}." >&2
    exit 1
fi

if [[ "$fence_mode" == "private-SSR-fence-required" ]]; then
    # Verify a public credential form, a cacheable public document, and a
    # cacheable static-asset control before the private responses.
    root_body_file="$CAPTURED_BODY"
    check_response public-login "/login" 200 "" 0 0 "" 1 public-form
    check_response public-cacheable-registration "/register" 200 "" 0 0 "" 1 public
    static_asset_path="$(python3 - "$root_body_file" <<'PY'
import re
import sys
from pathlib import Path

html = Path(sys.argv[1]).read_text(errors="replace")
matches = re.findall(r'''(?:src|href)=["'](/_next/static/[^"'?#]+\.(?:js|css))["']''', html, flags=re.IGNORECASE)
print(matches[0] if matches else "")
PY
)"
    if [[ -z "$static_asset_path" ]]; then
        echo "The production root document did not reference a Next static JavaScript or CSS asset." >&2
        exit 1
    fi
    check_response public-static-framework-asset "$static_asset_path" 200 "" 0 0 "" 0 asset

    # Use only ordinary application routes and a locally authorized synthetic
    # principal; the configured probe route is a served private 200 document.
    private_conversation="/chat/550e8400-e29b-41d4-a716-446655440000"
    check_response anonymous-private-redirect "$private_conversation" 307 "" 0 0 "/login?next=$(python3 -c 'import urllib.parse,sys; print(urllib.parse.quote(sys.argv[1], safe=""))' "$private_conversation")"
    check_response authenticated-private-200 "$fence_probe_path" 200 "$smoke_cookie" 0 0 "" 1 private
    # The anonymous response from this same route must carry the fence itself.
    # A redirect target's headers cannot satisfy the configured route's policy.
    check_response anonymous-configured-route "$fence_probe_path" "2xx/3xx"
    check_response unknown-route-404 "/__web_container_smoke_private_cache_not_found__" 404
    check_response private-rsc-200 "/projects.rsc" 200 "$smoke_cookie"

    # Kept only as an explicit legacy opt-in; the normal release workflow does
    # not issue non-standard path-shape requests.
    if [[ "$enable_raw_path_probe" == "1" ]]; then
        raw_path="/api/../projects"
        capture_response raw-api-traversal "$raw_path" "" 0 1
        case "$CAPTURED_STATUS" in
            307) raw_location="/login?next=%2Fprojects" ;;
            404) raw_location="" ;;
            *)
                echo "legacy path-shape case returned HTTP ${CAPTURED_STATUS:-no-status}." >&2
                exit 1
                ;;
        esac
        validate_response "$CAPTURED_HEADERS" "$CAPTURED_BODY" "$CAPTURED_STATUS" "$CAPTURED_STATUS" "legacy path-shape case" "$raw_location"
    fi
    echo "Web container smoke passed: public login, cacheable registration and static asset controls plus authenticated private 200, anonymous redirect, 404, and private RSC responses."
else
    echo "Web container smoke passed: root document and security headers are healthy (compatible mode; no private-route probe issued)."
fi
passed=1
