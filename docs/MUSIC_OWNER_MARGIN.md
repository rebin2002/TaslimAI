# Music Studio owner margin (backend)

The API exposes `GET` and `PUT /api/admin/owner/music-margin`. Both require the exact immutable subject configured as `Security:PlatformOwnerSubjectId` and the existing active `TaslimAdministrator` authorization. A workspace owner or another active administrator is not sufficient. Missing or malformed configuration denies access; the service does not create roles or promote users. Set `Security__PlatformOwnerSubjectId` only in the API deployment environment, after the subject already has the active administrator role.

The default `minimumMarginPercent` is 30. PUT accepts `minimumMarginPercent` and `expectedMarginPercent`, validates both in the inclusive 0–100 range, requires the normal antiforgery token, and updates the singleton setting with a database compare-and-swap. Successful and stale writes are recorded in the existing append-only admin operation audit table in the same transaction. A stale expected value returns 409 with the current `{ "minimumMarginPercent": number }` shape.

At both Music provider-attempt reservation and the last server-side check immediately before a real provider call, the policy compares the complete conservative maximum Music provider exposure (including pending or unknown-outcome submissions) against:

`net revenue after fees * (100 - minimum margin percent) / 100`

**Paid execution is deliberately fail-closed in this branch.** The current billing schema records neither verified processor fees/net revenue nor a guaranteed provider maximum that includes all unresolved Music outcomes. Gross plan prices, estimates, or known settled spend are not substitutes. The production evidence source therefore returns no proof and real Mubert/Stable Audio reserve and dispatch attempts are rejected. Test-only providers and existing no-charge paths are unchanged. This work does not enable Music, paid providers, or customer charging; it does not permit paid-run validation.

The PR remains subject to its Finance disposition before merge. A future Finance-reviewed implementation must supply auditable net-revenue-after-fees evidence and a reliable cumulative maximum with explicit pending/unknown-outcome coverage before the guard can allow paid dispatch.
