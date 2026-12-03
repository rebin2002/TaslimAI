# Provider-spend receipt readiness: Research and Social

## Scope and current behavior

An enabled Research or Social route can make its first paid attempt against a matching durable USD reservation. A missing provider account scope or unconnected verifier keeps the estimated spend reserved. Ambiguous verifiers or discovery errors stop dispatch. A prior attempt can be disregarded only when its durable record proves no dispatch. Contradictory evidence or an unresolved charge blocks a second paid attempt, including after cancellation or recovery.

A valid result is published while the reservation remains pending and the customer charge stays at zero. Adapter usage or a partial Research stage cannot settle that reservation. Settlement requires authenticated matching evidence for the complete cost or explicit no-spend. The configured Research and Social availability controls still apply.

## Evidence and configuration for settlement

For every provider key actually selected by a route, operators must supply a stable opaque account identifier under configuration section `ProviderAccountScopes:AccountScopes`, keyed by the exact provider key. The value must identify the billed provider account/project and must not be an API key, bearer token, or other secret. `ConfiguredProviderAccountScopeResolver` hashes the normalized provider key and opaque identity before persisting it. No such production value is added here.

A provider-specific server implementation must be registered as `IProviderSpendReceiptVerifier` and must authenticate provider-native evidence using server-side credentials. It must correlate the evidence to the immutable generation job ID, original attempt ID and idempotency key, original attempt concurrency token, exact provider account scope, and exact provider execution. It must return a unique receipt ID, SHA-256 evidence digest, USD final cost or explicit no-spend proof, and a supported evidence source. Adapter token counts, local success/failure strings, configured estimates, and provider execution IDs alone are not proof. A readback must use a concrete execution ID already recorded on that attempt. Evidence reuse across attempts/accounts must be rejected.

Research requires particular care: `ResearchGenerationJobHandler` can call `OpenAiResearchSearchProvider` for web search and then `AiResearchReportProvider` for report generation. The current shared attempt record is not proof of all stage-level charges by itself. A production verifier must have authenticated, per-call evidence for every metered Research stage and bind/aggregate it to the original attempt, or the route must be redesigned to create and settle one durable attempt per provider call. Social uses `AiSocialGenerationProvider` via the AI completion router; its selected upstream provider must likewise return authenticated evidence that can be correlated to the durable attempt. Neither route currently persists provider-native receipt IDs/execution IDs sufficient to claim this evidence is available.

To enable settlement, implement and test the applicable provider verifier and adapter evidence capture, configure the non-secret account scope, register exactly one verifier for each used provider key, prove final-cost and explicit-no-spend handling with provider-free tests, and run the integration checks against provider sandbox/read-only evidence where available. Retain the unverified reservation until authentic evidence is available.

## Terminal recovery

For a failed or cancelled job, readback now authenticates against the immutable `GenerationProviderAttempt.JobConcurrencyToken`, not a later job claim token. A matching receipt may finalize only that attempt; it cannot change the job's terminal state. Aggregate verified cost is written to the original nonbillable terminal usage transaction, preserving its Failed/Cancelled status, zero customer charge, zero reversal, and `IsBillable = false`. Repeated reconciliation is idempotent. This records provider spend for internal accounting; it does not charge the customer.

## Separate #1244 handoff

This shared #1077 repair does not modify the separate route-specific `ResearchSocialRetryAdmissionService.EvaluateCurrentAsync` quote gate reviewed in PR #1244. That gate currently rejects an unresolved quote before invoking receipt readback. Its owner should call the shared immutable-attempt terminal receipt recovery (or consume the reconciled durable receipt state) before rejecting, and add a failed/cancelled matching-readback regression test. Do not treat this shared patch as closing that separate inline finding.
