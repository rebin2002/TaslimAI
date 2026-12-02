# Temporary Registration-Partition Qualification

**Short-lived qualification branch only.** This diagnostic is based directly on #898 commit `30c82f131238bc9668415e8d5c618307a81a1368` and is not intended for the #898 product PR, merge, or production deployment. The API adds one read-only GET only when all of these are true: the ASP.NET environment is `Staging`, the explicit qualification flag is `true`, and two independent 32-byte secrets are present. Production never maps this route, even if the flag and secrets are accidentally copied there.

## Scope and response

The only temporary route is `GET /_qualification/registration-partition-tag`. It requires `Authorization: Bearer <temporary-token>`; an absent or invalid token gets an empty `404`. The response to a valid request is only 32 lowercase hexadecimal characters (`text/plain`) with `Cache-Control: no-store` and `Pragma: no-cache`. There is no registration call, database/storage access, provider call, limiter-policy change, or response containing an IP address, request header, account/user information, or registration result.

The peer selection is shared with the existing registration limiter: it reads only `HttpContext.Connection.RemoteIpAddress`, normalizes IPv4-mapped IPv6, and maps a missing peer to the same shared `registration:peerless` partition. The comparison tag is a second HMAC using a staging-only key, not the limiter's internal digest. Set the same temporary tag key on every replica so the diagnostic remains comparable if Railway routes requests to different API replicas. Client-supplied `X-Forwarded-For`, cookies, authorization identity, and connection IDs do not affect the tag. Existing limits remain unchanged: 10 registrations per 15 minutes for a remote peer, 600 per 15 minutes for an observed loopback peer, and the two-permit registration concurrency bound.

## Existing #898 acceptance state

The #898 acceptance notes say the combined #898/#890 implementation and existing focused suites are complete; the recorded registration/partition and admin/bootstrap results were 52/52 and 55/55, and the reported Billing/Usage/Credit/measured-Movie regression selection was 151 passed, two optional skips, zero failures on the supplied baseline. This qualification branch does not repeat or replace that work.

The remaining release gates recorded on #898 are an independent qualified Security review and the real-public-ingress topology/availability decision. The local Kestrel tests here exercise the temporary route and real socket-peer selection only. The release owner must run the two-request check against the isolated Railway staging service to collect the real-ingress observation; it is not an independent security approval and does not authorize promotion by itself.

## Disposable Railway staging setup

Create a **separate disposable API service/project or isolated Railway environment** from this branch. Do not point it at the production service, production database, production storage, or production secrets, and do not change any production settings. No paid AI, billing, storage, or other provider needs to be enabled for this diagnostic. If the API needs dependencies to boot in the chosen environment, use disposable staging-only resources and settings.

Use the existing API image, with these exact build/runtime values:

| Setting | Value |
| --- | --- |
| Repository root directory / Docker build context | `apps/api` |
| Dockerfile path relative to that root | `Dockerfile` (repository path `apps/api/Dockerfile`) |
| Kestrel/container port | `8080` (`ASPNETCORE_HTTP_PORTS=8080`; Dockerfile `EXPOSE 8080`) |
| Railway service target/`PORT` | `8080` |
| Railway process health-check path | `/health/live` |
| Health-check method | `GET` |
| API replica/autoscaling setting | One replica; disable autoscaling for the comparison |

`/health/live` checks process liveness and avoids making the qualification decision depend on database/storage readiness. The diagnostic endpoint itself is not a health probe and should be called exactly twice for the comparison. Do not configure `/health/ready` as the sole probe if this disposable service does not have its isolated readiness dependencies.

In the disposable service's private variables, set `ASPNETCORE_ENVIRONMENT=Staging`, `TASLIM_REGISTRATION_PARTITION_QUALIFICATION_ENABLED=true`, and generate two independent one-off secrets:

```sh
openssl rand -hex 32  # value for TASLIM_REGISTRATION_PARTITION_QUALIFICATION_TOKEN
openssl rand -hex 32  # value for TASLIM_REGISTRATION_PARTITION_TAG_KEY
```

Enter the generated values directly into that staging service's secret-variable UI. Do not commit them, paste them into the branch, or send them in requests other than the bearer token below. Put the same tag key in all replicas of this one disposable service; keep the token and tag key out of source control and deployment logs.

## Two ordinary GETs through public Railway ingress

From each of two independently authorized client machines/networks, make one ordinary HTTPS GET to the **public domain of the disposable staging service**. Use the same temporary bearer token; do not send forwarded-IP or custom identity headers, cookies, or a query string. Save only the two returned tags long enough to compare them:

```sh
curl --fail --silent --show-error \
  -H "Authorization: Bearer $TASLIM_REGISTRATION_PARTITION_QUALIFICATION_TOKEN" \
  "https://<disposable-staging-domain>/_qualification/registration-partition-tag"
```

A matching tag means both requests selected the same normalized immediate peer (or the shared peerless fallback), absent the negligible chance of a 128-bit tag collision. With the service held at one replica, that is the same in-memory registration bucket; different tags mean different peer partition identities. The current limiter state is process-local, so if requests reach different API replicas, matching peer tags alone do not mean the counters share one bucket—hence the single-replica requirement. This is a measurement of the identity the current registration code actually uses—not a registration attempt, abuse test, or request to exhaust the 10-signup bucket. Do not retry repeatedly, generate signups, or send artificial load.

## If legitimate users share one ten-signup bucket

If the tags match, every registration arriving through that same selected peer shares the existing 10-per-15-minute allowance. One ordinary GET does not reveal who shares the peer or how many users are behind it. Do not treat equality alone as a reason to trust arbitrary forwarded headers, partition by user-supplied identity, or remove the cap. For a release-compatible response, preserve the current bounded policy while the independent reviewer evaluates a narrow alternative: accept client-address metadata only from a documented, verified trusted ingress (never directly from an arbitrary client header), retain the same registration cap/concurrency bounds, and add spoofing plus public-ingress regression coverage before any product PR change. If no trustworthy per-client identity is available, keep the shared bound and use a user-safe 429/retry/support path or a separately reviewed invitation/verified-organization onboarding flow rather than silently granting unlimited registrations. This branch implements none of those product changes.

## Cleanup

1. Stop or delete the disposable Railway service and its public domain immediately after the two authorized GETs and evidence capture.
2. Remove `TASLIM_REGISTRATION_PARTITION_QUALIFICATION_ENABLED`, the temporary bearer token, and the temporary tag key from that service; revoke/rotate them if they were exposed.
3. Retain only the two opaque tags plus the observed result in the release evidence. Do not retain request headers, IPs, or client-identifying notes.
4. Delete the short-lived qualification branch after the owner records the decision. Do not cherry-pick or merge this diagnostic into #898 or production.
