# PR #1315 / #269 qualification

This qualification covers the existing branch `ci/movie-priced-intent-269-qualification`, starting from authorized head `89538fbdb77aa599ed2b337253b9a740f85584b4`. The acceptance context and requested dependency are recorded in the PR comment and the qualified #269 source commit [1] [2].

## Current-main reconciliation and qualified candidate

The qualified code candidate is `1d8b3034efa3eb11cb92e157b1cd2e8bbe82572b` on the existing #269 branch `fix/movie-idempotent-clip-reconciliation`. Its merge ancestry preserves #269 remote head `f24b08b51ec503ae389b25947a6c204a661c1626`, #1315 remote head `e867bb291d418f4395f0ed1e0982ac5b105910cc`, and refreshed `main` `8ba73f3ebbafdbce73620585ddc426bcbad745de`. Local merge `959f076768eef32cc35be4b0c37aa5c51e794dd0` preserves #1315 as a distinct parent; `1d8b3034` then merges the latest `main` change (#1325). The protected `main` ref was not modified.

The exact candidate tree built with 0 errors and 83 warnings. The focused API matrix passed **50/50 with zero skips**, including the latest-main `MovieProviderFakeFinalizationE2ETests` change. Its PostgreSQL suites passed `MovieClipRetryPostgresTests` **4/4**, `ApprovedMovieRenderPersistencePostgresTests` **6/6**, and `ApprovedMovieRenderCommitBoundaryPostgresTests` **5/5**. Tests used only disposable `taslim_tests`, synthetic role `taslim_test_runner`, synthetic users, and fake providers. The web unit suite passed **2,628/2,628 tests across 345 files**; scoped TypeScript checking for the changed Movie files passed; ESLint had 0 errors and 3 warnings in untouched files. Full `pnpm typecheck` remains blocked by the unrelated existing missing `vite` dependency imported by `apps/web/e2e/academic-identity-mount/vite.harness.config.ts`.

The planned publication target is the existing #269 branch only, and the candidate is a forward-only descendant of its remote head. The remote #1315 branch remains at `e867bb29` and is not synchronized or closed; this is an explicit residual branch difference, not a claim that the two PR branches are identical. No push has occurred yet. No new PR, PR closure/merge, deployment, or release-workflow dispatch has occurred.

Security evidence remains finding-specific and refers to an older head, so it is not blanket acceptance of this candidate. Finance acceptance is not present and remains outstanding; Migration Safety acceptance remains applicable. Preserve the #1077-first financial order and keep #1242 Story/timeline work separate. These are review/release gates; only the three authorized release workflows may be considered after current approvals and hosted checks.

## Changes and invariants

The approved-render path now persists the pending job, provisional clip, continuity snapshot, production version, stage transition, and zero-charge usage reservation as one coordinated publication flow. Durable read-back verifies the exact job fingerprint and complete clip/snapshot/version/transition/reservation graph after ambiguous transaction outcomes. If the outcome cannot be proven, the flow preserves the unknown state rather than deleting potentially committed records or dispatching a second job. Same-key replay reuses the canonical pending job and only publishes after its durable links are verified.

The approved-render retry route is restored through the generation-job controller and movie orchestrator. Retry lineage remains server-controlled, participates in pending fingerprints and same-key replay validation, and rejects a mismatched retry source. A retry retains the approved source quote fingerprint while current pricing is recalculated. Generic retry remains fail-closed for approved movie jobs.

The PostgreSQL regression suites assert exact persisted fingerprints, one canonical job/reservation/version/transition, and snapshot-count deltas. They exercise equal concurrent requests and fault injection around both the pending-job and publication transaction boundaries, including commit-success/lost-acknowledgement recovery. The original pending-publication fixtures were updated to create correctly hashed continuity snapshots and bind them to clips and versions; the production linkage validator was not weakened.

No external accounting rule was needed. Runtime duration remains fail-closed: missing measured provider duration prevents clip publication. The provider adapter’s existing 10-second accepted / 11-second rejected boundary is unchanged. Only the fake accounting providers explicitly declare the test-only synthetic range of 1–60 seconds; the 24- and 60-second cases are supported and 61 seconds is rejected.

## Historical verification evidence (earlier head)

The two approved-render PostgreSQL suites passed **11/11** tests. They cover same-key replay, concurrent equal requests and loser cleanup, cancellation before publication, unknown-price rollback, retry lineage, exact fingerprint persistence, and ambiguous commit recovery. The no-charge persistence rollback test passed **1/1** and confirms the continuity-snapshot count returns to its baseline.

After updating its synthetic persistence fixtures, `GenerationJobPendingPublicationTests` passed **18/18**, including the disposable PostgreSQL CAS contention case, same-job replay, incomplete-graph fail-closed cases, and lost-commit-acknowledgement recovery. The selected worker-accounting and duration checks passed **13/13**. These include the unchanged 10/11-second adapter boundary, the test-only 24/60/61-second capability rows, and all eight hosted-CI accounting fixtures listed below.

After the final atomic pending-graph and zero-charge read-back edits, the API test project built with **zero errors** and the combined focused API matrix passed **68/68**. It included both approved-render PostgreSQL suites (11 cases), pending publication (18), deferred-publication worker checks (2), worker-accounting and duration checks (13), no-charge rollback (1), and 23 existing priced-intent, quote, quality-intent, and production API cases. PostgreSQL tests used the isolated `taslim_tests` database and fake providers only.

The named hosted-CI fixtures from the reported run [3] are:

- `MovieWorkerProviderFailureAccountingTests.Provider_failure_after_quoted_admission_fails_without_asset_or_customer_charge`: failed provider status after admission leaves no output, asset, customer charge, or debit.
- `MovieMeasuredDurationSuccessAccountingTests.Ready_clip_and_single_usage_finalization_follow_the_ffprobe_measured_runtime`: one ready clip and one completed usage row follow the measured runtime, with known actual provider cost and no customer charge.
- `MovieDurationFailureAccountingTests.Missing_provider_duration_fails_before_clip_publication_and_keeps_known_provider_cost_nonbillable`: missing measured duration fails closed, preserves the known actual cost, and creates no output or charge.
- `MalformedMetadataMovieTests.Invalid_publication_metadata_fails_without_outputs_or_customer_charge_and_retains_actual_provider_cost`: malformed publication metadata yields no output or charge while retaining the known actual cost.
- Four theory rows for `MovieInvalidOutputCostAccountingTests.Invalid_output_records_only_valid_usd_spend_without_customer_charge`: EUR actual `0.037` with USD estimate `0.05` records `Unknown` basis and `0` USD; USD actual `-0.01` with estimate `0.05` falls back to `Estimated` and `0.05` USD; no actual with USD estimate `0.05` records `Estimated` and `0.05` USD; and USD actual `0.037` marked `Estimated` with estimate `0.05` records `Estimated` and `0.05` USD. All four rows assert zero customer charge and non-billable usage.

The frontend Vitest run passed **2,563 tests across 336 files**. Web typecheck passed. ESLint completed with **zero errors** and three warnings in untouched files.

A complete API run before the pending-publication fixture repair finished with **4,728 passed, one skipped, and 23 failed out of 4,752**. Eight failures were in `GenerationJobPendingPublicationTests`; after the fixture repair, that whole class passed 18/18 in isolation. The full API suite was not rerun after the fixture repair or final pending-transaction changes. The other 15 failures are sandbox test-environment gates, not approved-render failures: 11 health-probe and two forwarded-header tests fail during startup in `DatabaseMigrator.ApplyAsync` when the local test host’s data source is parsed as an Npgsql connection string (`Couldn't set datasource`), and two migration-session tests cannot create their disposable databases because the isolated `taslim_test` role lacks `CREATEDB`. The latter privilege was not added, and no non-test database was used.

The hosted API job supplied for qualification was on the original authorized head and reported **4,749 passed, one skipped, and eight failed** [3]. The eight listed worker-accounting cases are covered by the passing targeted checks above. A new hosted CI result for the updated branch remains a release gate; the local sandbox run is not represented as a full-suite pass.

## Release state

Work remains limited to existing PR branches. No new PR was created, closed, or merged, and no protected `main` ref was modified; latest `main` was merged only into the #269 candidate branch. No live provider, paid activity, production configuration, or non-test database was used. The full API suite was not rerun on the candidate, and its updated hosted checks remain outstanding; the sandbox-only full-suite limitations above remain explicit. The #1315 branch remains separate at `e867bb29` pending owner review of the documented residual.

## References

[1]: https://github.com/rebin2002/TaslimAI/pull/1315#issuecomment-7292158710 "PR #1315 acceptance comment"
[2]: https://github.com/rebin2002/TaslimAI/commit/9fbaf3c3d6d5982d7c1a3b8431e2ee5260047eb8 "Qualified #269 approved movie render publication lifecycle commit"
[3]: https://github.com/rebin2002/TaslimAI/actions/runs/46512821418/job/142180399009 "Hosted API CI run 46512821418 job 142180399009"
