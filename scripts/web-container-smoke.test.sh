#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

bin_dir="$tmp_dir/bin"
mkdir -p "$bin_dir"
cat > "$bin_dir/docker" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
printf 'docker %s\n' "$*" >> "${SMOKE_COMMAND_LOG:?}"
case "${1:-}" in
    run) printf 'container-id\n' ;;
    logs|rm) ;;
    *) echo "unexpected docker command: $*" >&2; exit 1 ;;
esac
STUB
cat > "$bin_dir/curl" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
printf 'curl %s\n' "$*" >> "${SMOKE_COMMAND_LOG:?}"
headers=''
body=''
url=''
cookie=''
follow=0
raw=0
while (($#)); do
    case "$1" in
        --dump-header) headers="$2"; shift 2 ;;
        --output) body="$2"; shift 2 ;;
        --write-out) shift 2 ;;
        --header)
            case "$2" in Cookie:*) cookie="${2#Cookie: }" ;; esac
            shift 2
            ;;
        --location) follow=1; shift ;;
        --path-as-is) raw=1; shift ;;
        http://*) url="$1"; shift ;;
        *) shift ;;
    esac
done
path="${url#http://127.0.0.1:3000}"
mode="${SMOKE_MODE:-happy}"
status='200'

write_private_block() {
    local response_status="$1"
    local content_type="$2"
    local location="${3:-}"
    local cache_mode="${4:-private}"
    printf 'HTTP/1.1 %s Smoke response\r\n' "$response_status"
    printf 'content-type: %s\r\n' "$content_type"
    printf 'x-content-type-options: nosniff\r\n'
    printf 'x-frame-options: DENY\r\n'
    if [[ -n "$location" ]]; then printf 'location: %s\r\n' "$location"; fi
    if [[ "$cache_mode" == 'private' ]]; then
        printf 'cache-control: private, no-cache, no-store, must-revalidate, max-age=0\r\n'
        printf 'x-robots-tag: noindex, nofollow, noarchive, nosnippet\r\n'
    fi
    printf '\r\n'
}

write_policy_block() {
    local response_status="$1"
    local cache_control="$2"
    local robots_tag="$3"
    printf 'HTTP/1.1 %s Smoke response\r\n' "$response_status"
    printf 'content-type: text/html; charset=utf-8\r\n'
    printf 'x-content-type-options: nosniff\r\n'
    printf 'x-frame-options: DENY\r\n'
    if [[ "$cache_control" != '__absent__' ]]; then
        printf 'cache-control: %s\r\n' "$cache_control"
    fi
    if [[ -n "$robots_tag" ]]; then printf 'x-robots-tag: %s\r\n' "$robots_tag"; fi
    printf '\r\n'
}

write_mixed_case_private_block() {
    printf 'HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nX-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nCache-Control: Private, No-Cache, No-Store, Must-Revalidate, Max-Age=0\r\nX-Robots-Tag: NOINDEX, NOFOLLOW, NOARCHIVE, NOSNIPPET\r\n\r\n'
}

write_public_form() {
    local policy="${1:-private, no-cache, no-store, max-age=0, must-revalidate}"
    printf 'HTTP/1.1 200 OK\r\ncontent-type: text/html; charset=utf-8\r\nx-content-type-options: nosniff\r\nx-frame-options: DENY\r\ncache-control: %s\r\n\r\n' "$policy"
}

write_public_asset() {
    local policy="${1:-public, max-age=31536000, immutable}"
    printf 'HTTP/1.1 200 OK\r\ncontent-type: image/x-icon\r\ncache-control: %s\r\n\r\n' "$policy"
}

# Existing root-chain cases retain coverage for terminal-block parsing.
if [[ "$path" == '/' ]]; then
    case "$mode" in
        happy|anonymous-configured-404|anonymous-configured-missing-policy|missing-private-policy|bad-authenticated-status|bad-unknown-status|bad-rsc-status|raw-unprotected|public-login-fenced|public-registration-shared|public-registration-no-store-missing|public-registration-rsc-shared|public-registration-fenced|public-asset-private|probe-no-private|probe-no-nostore|probe-cc-absent|probe-smaxage|probe-public|probe-positive-maxage|probe-unparseable-maxage|probe-robots-missing|probe-404|probe-unreachable|probe-compliant-mixedcase)
            write_private_block '200 OK' 'text/html; charset=utf-8' > "$headers"
            ;;
        compatible-smaxage)
            write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=0, s-maxage=60' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
            ;;
        compatible-public)
            write_policy_block '200 OK' 'private, public, no-cache, no-store, must-revalidate, max-age=0' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
            ;;
        compatible-positive-maxage)
            write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=60' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
            ;;
        compatible-unparseable-maxage)
            write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=abc' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
            ;;
        compatible-noindex-missing)
            write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=0' 'nofollow, noarchive, nosnippet' > "$headers"
            ;;
        pre-fence)
            printf 'HTTP/1.1 200 OK\r\ncontent-type: text/html; charset=utf-8\r\nx-content-type-options: nosniff\r\nx-frame-options: DENY\r\ncache-control: public, max-age=31536000, s-maxage=31536000\r\n\r\n' > "$headers"
            ;;
        redirect-headers)
            printf 'HTTP/1.1 301 Moved Permanently\r\nlocation: https://app.example.test/\r\ncontent-type: text/html; charset=utf-8\r\nx-content-type-options: nosniff\r\nx-frame-options: DENY\r\ncontent-length: 0\r\n\r\n' > "$headers"
            printf 'HTTP/1.1 200 OK\r\ncontent-type: text/html; charset=utf-8\r\ncontent-length: 64\r\n\r\n' >> "$headers"
            ;;
        redirect-headerless-terminal)
            printf 'HTTP/1.1 301 Moved Permanently\r\ncontent-type: text/html\r\nx-content-type-options: nosniff\r\nx-frame-options: DENY\r\nlocation: /final\r\n\r\n' > "$headers"
            printf 'HTTP/1.1 200 OK\r\n\r\n' >> "$headers"
            ;;
        redirect-partial)
            printf 'HTTP/1.1 301 Moved Permanently\r\nlocation: https://app.example.test/\r\nx-frame-options: DENY\r\ncontent-length: 0\r\n\r\n' > "$headers"
            printf 'HTTP/1.1 200 OK\r\ncontent-type: text/html; charset=utf-8\r\nx-content-type-options: nosniff\r\n\r\n' >> "$headers"
            ;;
        redirect-valid)
            printf 'HTTP/1.1 301 Moved Permanently\r\nlocation: https://app.example.test/\r\ncontent-length: 0\r\n\r\n' > "$headers"
            write_private_block '200 OK' 'text/html; charset=utf-8' >> "$headers"
            ;;
        redirect-stale-status)
            write_private_block '200 OK' 'text/html; charset=utf-8' > "$headers"
            printf 'HTTP/1.1 503 Service Unavailable\r\ncontent-type: text/html; charset=utf-8\r\n\r\n' >> "$headers"
            status='503'
            ;;
        no-block)
            : > "$headers"
            ;;
        unparseable-status)
            write_private_block '200 OK' 'text/html; charset=utf-8' > "$headers"
            printf 'HTTP/1.1 - -\r\n\r\n' >> "$headers"
            ;;
        *) echo "unknown SMOKE_MODE: $mode" >&2; exit 2 ;;
    esac
    printf '<!doctype html><html><head><title>Taslim.ai</title></head><body><script src="/_next/static/chunks/smoke.js"></script>Taslim</body></html>\n' > "$body"
    printf '%s' "$status"
    exit 0
fi

if [[ ( "$path" == /projects || "$path" == /account/billing ) && -z "$cookie" ]]; then
    if [[ "$follow" == 1 ]]; then
        echo 'The anonymous configured route must be checked before following a redirect.' >&2
        exit 1
    fi
    status='307'
    [[ "$path" == /account/billing ]] && status='200'
    [[ "$mode" == anonymous-configured-404 ]] && status='404'
    if [[ "$mode" == anonymous-configured-missing-policy ]]; then
        write_private_block "$status" 'text/html' '' missing > "$headers"
    else
        write_private_block "$status" 'text/html' > "$headers"
    fi
    printf '<html>synthetic</html>\n' > "$body"
    printf '%s' "$status"
    exit 0
fi

case "$path" in
    /chat/550e8400-e29b-41d4-a716-446655440000)
        status='307'
        write_private_block '307 Temporary Redirect' 'text/html; charset=utf-8' '/login?next=%2Fchat%2F550e8400-e29b-41d4-a716-446655440000' > "$headers"
        ;;
    /projects|/account/billing)
        case "$mode" in
            bad-authenticated-status)
                status='307'
                write_private_block '307 Temporary Redirect' 'text/html; charset=utf-8' "/login?next=$(python3 -c 'import urllib.parse,sys; print(urllib.parse.quote(sys.argv[1], safe=""))' "$path")" > "$headers"
                ;;
            probe-unreachable)
                status='000'
                : > "$headers"
                ;;
            probe-404)
                status='404'
                write_private_block '404 Not Found' 'text/html; charset=utf-8' > "$headers"
                ;;
            probe-compliant-mixedcase)
                status='200'
                write_mixed_case_private_block > "$headers"
                ;;
            probe-no-private)
                status='200'
                write_policy_block '200 OK' 'no-cache, no-store, must-revalidate, max-age=0' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-no-nostore)
                status='200'
                write_policy_block '200 OK' 'private, no-cache, must-revalidate, max-age=0' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-cc-absent)
                status='200'
                write_policy_block '200 OK' '__absent__' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-smaxage)
                status='200'
                write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=0, s-maxage=60' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-public)
                status='200'
                write_policy_block '200 OK' 'private, public, no-cache, no-store, must-revalidate, max-age=0' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-positive-maxage)
                status='200'
                write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=0, max-age=60' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-unparseable-maxage)
                status='200'
                write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=0, max-age=abc' 'noindex, nofollow, noarchive, nosnippet' > "$headers"
                ;;
            probe-robots-missing)
                status='200'
                write_policy_block '200 OK' 'private, no-cache, no-store, must-revalidate, max-age=0' '' > "$headers"
                ;;
            *)
                status='200'
                cache_mode='private'
                [[ "$mode" == 'missing-private-policy' ]] && cache_mode='missing'
                write_private_block '200 OK' 'text/html; charset=utf-8' '' "$cache_mode" > "$headers"
                ;;
        esac
        ;;
    /__web_container_smoke_private_cache_not_found__)
        if [[ "$mode" == 'bad-unknown-status' ]]; then status='200'; else status='404'; fi
        write_private_block "$status Not Found" 'text/html; charset=utf-8' > "$headers"
        ;;
    /projects.rsc)
        if [[ "$mode" == 'bad-rsc-status' ]]; then status='307'; else status='200'; fi
        write_private_block "$status RSC" 'text/x-component; charset=utf-8' > "$headers"
        ;;
    /login)
        if [[ "$mode" == 'public-login-fenced' ]]; then
            write_private_block '200 OK' 'text/html; charset=utf-8' > "$headers"
        else
            write_public_form > "$headers"
        fi
        ;;
    /register|/register.rsc)
        case "$mode:$path" in
            public-registration-shared:/register)
                write_public_form 's-maxage=31536000' > "$headers" ;;
            public-registration-no-store-missing:/register)
                write_public_form 'private, no-cache, max-age=0, must-revalidate' > "$headers" ;;
            public-registration-rsc-shared:/register.rsc)
                write_public_form 'private, no-cache, no-store, max-age=0, must-revalidate, s-maxage=60' > "$headers" ;;
            public-registration-fenced:/register)
                write_private_block '200 OK' 'text/html; charset=utf-8' > "$headers" ;;
            *) write_public_form > "$headers" ;;
        esac
        ;;
    /_next/static/chunks/smoke.js)
        if [[ "$mode" == 'public-asset-private' ]]; then
            write_public_asset 'private, no-store' > "$headers"
        else
            write_public_asset > "$headers"
        fi
        ;;
    /api/../projects)
        status='307'
        cache_mode='private'
        [[ "$mode" == 'raw-unprotected' ]] && cache_mode='missing'
        if [[ "$raw" != '1' ]]; then
            echo 'smoke test did not preserve raw path segments' >&2
            exit 1
        fi
        write_private_block '307 Temporary Redirect' 'text/html; charset=utf-8' '/login?next=%2Fprojects' "$cache_mode" > "$headers"
        ;;
    *)
        status='404'
        write_private_block '404 Not Found' 'text/html; charset=utf-8' > "$headers"
        ;;
esac
printf '<!doctype html><html><body>synthetic smoke response</body></html>\n' > "$body"
printf '%s' "$status"
STUB
cat > "$bin_dir/sleep" <<'STUB'
#!/usr/bin/env bash
exit 0
STUB
chmod +x "$bin_dir/docker" "$bin_dir/curl" "$bin_dir/sleep"

log_file="$tmp_dir/commands.log"
PATH="$bin_dir:$PATH" \
SMOKE_COMMAND_LOG="$log_file" \
WEB_SMOKE_FENCE_MODE=private-SSR-fence-required \
WEB_SMOKE_ENABLE_RAW_PATH_PROBE=0 \
CONTAINER_NAME=web-container-smoke-test \
bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 5

assert_log_contains() {
    local expected="$1"
    grep -F -- "$expected" "$log_file" >/dev/null || {
        echo "Expected command log entry was not found: $expected" >&2
        cat "$log_file" >&2
        exit 1
    }
}

assert_log_contains 'docker run --detach --publish 3000:3000 --name web-container-smoke-test'
assert_log_contains '--mount type=bind,src='
assert_log_contains 'readonly'
assert_log_contains '--env NODE_OPTIONS=--require=/tmp/web-container-smoke-auth/auth-smoke.cjs'
assert_log_contains '--env NODE_ENV=production'
assert_log_contains '--env PORT=3000'
assert_log_contains '--env HOSTNAME=0.0.0.0'
assert_log_contains 'http://127.0.0.1:3000/'
assert_log_contains 'http://127.0.0.1:3000/chat/550e8400-e29b-41d4-a716-446655440000'
assert_log_contains 'http://127.0.0.1:3000/projects'
assert_log_contains 'Cookie: taslim.auth=web-container-smoke-synthetic-session'
assert_log_contains 'http://127.0.0.1:3000/__web_container_smoke_private_cache_not_found__'
assert_log_contains 'http://127.0.0.1:3000/projects.rsc'
assert_log_contains 'http://127.0.0.1:3000/login'
assert_log_contains 'http://127.0.0.1:3000/register'
assert_log_contains 'http://127.0.0.1:3000/register.rsc'
assert_log_contains 'http://127.0.0.1:3000/_next/static/chunks/smoke.js'
if grep -F -- '/api/../projects' "$log_file" >/dev/null; then
    echo 'The normal smoke contract must not issue a non-standard request path.' >&2
    cat "$log_file" >&2
    exit 1
fi
assert_log_contains 'docker rm --force web-container-smoke-test'

expect_rejected() {
    local mode="$1"
    local expected_reason="$2"
    local fence_mode="${3:-private-SSR-fence-required}"
    local mode_log="$tmp_dir/$mode.log"
    local mode_out="$tmp_dir/$mode.output"
    if PATH="$bin_dir:$PATH" \
        SMOKE_COMMAND_LOG="$mode_log" \
        SMOKE_MODE="$mode" \
        WEB_SMOKE_FENCE_MODE="$fence_mode" \
        WEB_SMOKE_ENABLE_RAW_PATH_PROBE=0 \
        CONTAINER_NAME="web-container-smoke-$mode" \
        bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 1 >"$mode_out" 2>&1; then
        echo "The web smoke gate accepted the $mode response chain." >&2
        cat "$mode_out" >&2
        exit 1
    fi
    grep -F -- "$expected_reason" "$mode_out" >/dev/null || {
        echo "The web smoke gate did not report the $mode failure reason: $expected_reason" >&2
        cat "$mode_out" >&2
        exit 1
    }
}

expect_rejected 'anonymous-configured-404' \
    'anonymous-configured-route (/projects): terminal HTTP status is 404, expected a document or redirect'
expect_rejected 'anonymous-configured-missing-policy' \
    'anonymous-configured-route (/projects): Cache-Control is missing required directive(s)'
expect_rejected 'redirect-headers' \
    'web root: terminal response is missing X-Content-Type-Options: nosniff'
expect_rejected 'redirect-headerless-terminal' \
    'web root: terminal response did not return an HTML content type'
expect_rejected 'redirect-partial' \
    'web root: terminal response is missing X-Frame-Options: DENY'
expect_rejected 'no-block' \
    'web root: no HTTP response block was captured'
expect_rejected 'unparseable-status' \
    'web root: terminal HTTP status line is not parseable'
expect_rejected 'redirect-stale-status' \
    'Timed out waiting for the web container root document on port 3000.'
expect_rejected 'missing-private-policy' \
    'authenticated-private-200 (/projects): Cache-Control is missing required directive(s)'
expect_rejected 'probe-no-private' \
    'authenticated-private-200 (/projects): Cache-Control is missing required directive(s): private'
expect_rejected 'probe-no-nostore' \
    'authenticated-private-200 (/projects): Cache-Control is missing required directive(s): no-store'
expect_rejected 'probe-cc-absent' \
    'authenticated-private-200 (/projects): Cache-Control is missing required directive(s)'
expect_rejected 'probe-smaxage' \
    'authenticated-private-200 (/projects): shared-cacheable Cache-Control directive is present: s-maxage=60'
expect_rejected 'probe-public' \
    'authenticated-private-200 (/projects): shared-cacheable Cache-Control directive is present: public'
expect_rejected 'probe-positive-maxage' \
    'authenticated-private-200 (/projects): Cache-Control max-age is not zero: max-age=60'
expect_rejected 'probe-unparseable-maxage' \
    'authenticated-private-200 (/projects): Cache-Control max-age is not zero: max-age=abc'
expect_rejected 'probe-robots-missing' \
    'authenticated-private-200 (/projects): X-Robots-Tag is missing directive(s): noarchive, nofollow, noindex, nosnippet'
expect_rejected 'probe-404' \
    'authenticated-private-200 (/projects): terminal HTTP status is 404, expected 200'
expect_rejected 'probe-unreachable' \
    'authenticated-private-200 (/projects): no HTTP response block was captured'
expect_rejected 'bad-authenticated-status' \
    'authenticated-private-200 (/projects): terminal HTTP status is 307, expected 200'
expect_rejected 'bad-unknown-status' \
    'unknown-route-404 (/__web_container_smoke_private_cache_not_found__): terminal HTTP status is 200, expected 404'
expect_rejected 'bad-rsc-status' \
    'private-rsc-200 (/projects.rsc): terminal HTTP status is 307, expected 200'
expect_rejected 'public-login-fenced' \
    'public-login (/login): public form unexpectedly received the private X-Robots-Tag fence'
expect_rejected 'public-registration-shared' \
    'public-registration (/register): Cache-Control is missing required directive(s)'
expect_rejected 'public-registration-no-store-missing' \
    'public-registration (/register): Cache-Control is missing required directive(s): no-store'
expect_rejected 'public-registration-rsc-shared' \
    'public-registration-rsc (/register.rsc): shared-cacheable Cache-Control directive is present: s-maxage=60'
expect_rejected 'public-registration-fenced' \
    'public-registration (/register): public form unexpectedly received the private X-Robots-Tag fence'
expect_rejected 'public-asset-private' \
    'public-static-framework-asset (/_next/static/chunks/smoke.js): static asset is missing a public Cache-Control directive'
expect_rejected 'pre-fence' \
    'web root: Cache-Control is missing required directive(s)'

# The compatible root contract must retain each #1043 coherence guard even
# when private-route probing is deliberately disabled for a pre-fence revision.
expect_rejected 'compatible-smaxage' \
    'web root: shared-cacheable Cache-Control directive is present alongside no-store' compatible
expect_rejected 'compatible-public' \
    'web root: shared-cacheable Cache-Control directive is present alongside no-store' compatible
expect_rejected 'compatible-positive-maxage' \
    'web root: Cache-Control max-age is not a non-positive integer' compatible
expect_rejected 'compatible-unparseable-maxage' \
    'web root: Cache-Control max-age is not a non-positive integer' compatible
expect_rejected 'compatible-noindex-missing' \
    'web root: X-Robots-Tag is missing noindex alongside no-store' compatible

# Header names and directive values are case-insensitive in the strict fence
# contract, including the selected authenticated private document.
mixed_case_log="$tmp_dir/probe-mixed-case.log"
if ! PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$mixed_case_log" \
    SMOKE_MODE=probe-compliant-mixedcase \
    WEB_SMOKE_FENCE_MODE=private-SSR-fence-required \
    WEB_SMOKE_ENABLE_RAW_PATH_PROBE=0 \
    CONTAINER_NAME=web-container-smoke-probe-mixed-case \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 5 \
    >"$tmp_dir/probe-mixed-case.output" 2>&1; then
    echo 'The strict fence mode rejected a compliant mixed-case private response.' >&2
    cat "$tmp_dir/probe-mixed-case.output" >&2
    exit 1
fi
grep -F 'http://127.0.0.1:3000/projects' "$mixed_case_log" >/dev/null || {
    echo 'The strict fence mode did not exercise the mixed-case private response.' >&2
    cat "$mixed_case_log" >&2
    exit 1
}

# The strict probe remains /projects by default, while an explicit valid path
# override must be used for the authenticated private-document check.
override_log="$tmp_dir/probe-override.log"
if ! PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$override_log" \
    SMOKE_MODE=happy \
    WEB_SMOKE_FENCE_MODE=private-SSR-fence-required \
    WEB_SMOKE_FENCE_PROBE_PATH=/account/billing \
    WEB_SMOKE_ENABLE_RAW_PATH_PROBE=0 \
    CONTAINER_NAME=web-container-smoke-probe-override \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 5 \
    >"$tmp_dir/probe-override.output" 2>&1; then
    echo 'The web smoke gate rejected a valid absolute fence probe path override.' >&2
    cat "$tmp_dir/probe-override.output" >&2
    exit 1
fi
grep -F 'http://127.0.0.1:3000/account/billing' "$override_log" >/dev/null || {
    echo 'The web smoke gate did not use the valid fence probe path override.' >&2
    cat "$override_log" >&2
    exit 1
}

if ! grep -F 'http://127.0.0.1:3000/account/billing' "$override_log" | grep -Fv 'Cookie:' | grep -Fv -- '--location' > /dev/null; then
    echo 'The configured route was not checked anonymously without following redirects.' >&2
    exit 1
fi

# A relative strict probe path is a configuration error and must fail before
# any container or HTTP command can run.
invalid_path_log="$tmp_dir/invalid-probe-path.log"
if PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$invalid_path_log" \
    SMOKE_MODE=happy \
    WEB_SMOKE_FENCE_MODE=private-SSR-fence-required \
    WEB_SMOKE_FENCE_PROBE_PATH=projects \
    WEB_SMOKE_ENABLE_RAW_PATH_PROBE=0 \
    CONTAINER_NAME=web-container-smoke-invalid-probe-path \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 1 \
    >"$tmp_dir/invalid-probe-path.output" 2>&1; then
    echo 'The web smoke gate accepted a relative fence probe path.' >&2
    cat "$tmp_dir/invalid-probe-path.output" >&2
    exit 1
fi
grep -F 'fence probe path must be an absolute URL path' \
    "$tmp_dir/invalid-probe-path.output" >/dev/null || {
    echo 'The web smoke gate did not reject the relative probe path with a configuration reason.' >&2
    cat "$tmp_dir/invalid-probe-path.output" >&2
    exit 1
}
if [[ -e "$invalid_path_log" ]]; then
    echo 'The invalid probe path reached the mocked container or HTTP commands.' >&2
    cat "$invalid_path_log" >&2
    exit 1
fi

# An unrecognised fence mode is also a configuration error and must fail before
# touching Docker or curl rather than silently selecting the compatible lane.
invalid_mode_log="$tmp_dir/invalid-fence-mode.log"
if PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$invalid_mode_log" \
    SMOKE_MODE=happy \
    WEB_SMOKE_FENCE_MODE=Private-SSR-Fence-Required \
    CONTAINER_NAME=web-container-smoke-invalid-fence-mode \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 1 \
    >"$tmp_dir/invalid-fence-mode.output" 2>&1; then
    echo 'The web smoke gate accepted an unrecognised fence mode.' >&2
    cat "$tmp_dir/invalid-fence-mode.output" >&2
    exit 1
fi
grep -F "fence mode must be 'compatible' or 'private-SSR-fence-required'" \
    "$tmp_dir/invalid-fence-mode.output" >/dev/null || {
    echo 'The web smoke gate did not reject the unrecognised fence mode with a configuration reason.' >&2
    cat "$tmp_dir/invalid-fence-mode.output" >&2
    exit 1
}
if [[ -e "$invalid_mode_log" ]]; then
    echo 'The invalid fence mode reached the mocked container or HTTP commands.' >&2
    cat "$invalid_mode_log" >&2
    exit 1
fi

# The default-compatible mode stays safe on an unfenced current-main control and does
# not request private/public route probes until the middleware is present.
compat_log="$tmp_dir/compatible-prefence.log"
if ! PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$compat_log" \
    SMOKE_MODE=pre-fence \
    WEB_SMOKE_ENABLE_RAW_PATH_PROBE=0 \
    CONTAINER_NAME=web-container-smoke-compatible-prefence \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 5 \
    >"$tmp_dir/compatible-prefence.output" 2>&1; then
    echo 'Compatible mode rejected the pre-fence framework root response.' >&2
    cat "$tmp_dir/compatible-prefence.output" >&2
    exit 1
fi
if grep -E -- '/projects|/login|/favicon\.ico' "$compat_log" >/dev/null; then
    echo 'Compatible mode must not probe private documents or public controls.' >&2
    cat "$compat_log" >&2
    exit 1
fi
grep -F 'compatible mode; no private-route probe issued' "$tmp_dir/compatible-prefence.output" >/dev/null || {
    echo 'Compatible mode did not report its non-probing posture.' >&2
    cat "$tmp_dir/compatible-prefence.output" >&2
    exit 1
}

# The default-compatible mode also remains green on the fenced root when the
# no-store policy is internally coherent, without probing private routes.
compatible_fenced_log="$tmp_dir/compatible-fenced.log"
if ! PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$compatible_fenced_log" \
    SMOKE_MODE=happy \
    CONTAINER_NAME=web-container-smoke-compatible-fenced \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 5 \
    >"$tmp_dir/compatible-fenced.output" 2>&1; then
    echo 'The default-compatible mode rejected the coherent fenced root response.' >&2
    cat "$tmp_dir/compatible-fenced.output" >&2
    exit 1
fi
if grep -E -- '/projects|/login|/favicon\.ico' "$compatible_fenced_log" >/dev/null; then
    echo 'Default-compatible mode must not probe private documents or public controls.' >&2
    cat "$compatible_fenced_log" >&2
    exit 1
fi
grep -F 'compatible mode; no private-route probe issued' "$tmp_dir/compatible-fenced.output" >/dev/null || {
    echo 'Default-compatible mode did not report its non-probing posture on a fenced root.' >&2
    cat "$tmp_dir/compatible-fenced.output" >&2
    exit 1
}

# The inherited non-standard path-shape contract remains in the historical
# fixture set but is explicitly excluded from the normal benign-route suite.
if [[ "${WEB_SMOKE_RUN_LEGACY_PATH_SHAPE_CASES:-0}" == "1" ]]; then
    expect_rejected 'raw-unprotected' \
        'legacy path-shape case: Cache-Control is missing required directive(s)'
fi

# A legitimate redirect chain whose terminal response satisfies the whole
# contract must still pass, so tightening the gate adds no false red.
valid_redirect_log="$tmp_dir/redirect-valid.log"
if ! PATH="$bin_dir:$PATH" \
    SMOKE_COMMAND_LOG="$valid_redirect_log" \
    SMOKE_MODE=redirect-valid \
    CONTAINER_NAME=web-container-smoke-redirect-valid \
    bash "$root/scripts/web-container-smoke.sh" taslim-web:test 3000 5 \
    >"$tmp_dir/redirect-valid.output" 2>&1; then
    echo 'The web smoke gate rejected a valid redirect chain with a compliant terminal response.' >&2
    cat "$tmp_dir/redirect-valid.output" >&2
    exit 1
fi
grep -F 'Web container smoke passed:' "$tmp_dir/redirect-valid.output" >/dev/null || {
    echo 'The web smoke gate did not report success for the compliant redirect chain.' >&2
    cat "$tmp_dir/redirect-valid.output" >&2
    exit 1
}

echo 'web-container-smoke script test passed.'
