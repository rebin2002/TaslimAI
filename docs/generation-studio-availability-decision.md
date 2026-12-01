# Generation studio availability policy and open beta decision

## Implemented policy

PR #710 enforces the existing per-studio availability settings on the generic generation-job lifecycle, in addition to the dedicated studio routes. `ResearchGeneration:Enabled` and `SocialGeneration:Enabled` govern Research and Social jobs; `VoiceGeneration:Enabled` and `MusicGeneration:Enabled` govern Voice and Music jobs. Voice and Music also require a configured provider key, matching the dedicated-route readiness policy.

The checks occur at generic job-service admission and retry, and again in the worker before handler selection or provider-budget attempt creation. This protects jobs that were queued before a setting changed and jobs recovered from an expired worker lease. The existing workspace authorization and retry-state checks remain in their prior order. Disabled work is finalized as a zero-charge failure; enabled studios are not blocked by an unrelated studio's setting.

No configuration defaults were changed. In the checked-in configuration at the time of this change, the base settings disable all four studios. The production settings enable Research and Social, while Voice and Music are disabled. Voice and Music remain unavailable when their provider key is blank or set to `unconfigured`, even if the module switch is enabled.

## Unresolved product decision: global beta block

The historical acceptance test required an unconditional block of Research, Social, Voice, and Music. That behavior is not equivalent to enforcing the configured switches: it would disable Research and Social despite their production settings being enabled. The product decision about whether to impose a global beta block independently of each studio's configured switch remains open.

This change intentionally does **not** implement that global block and does not alter production or base settings. A follow-up product decision must either preserve the existing per-studio availability model or explicitly authorize a separate global beta policy and its effect on currently enabled studios. Until that decision is made, the configured per-studio switches are authoritative.

## Validation boundary

The replacement acceptance coverage uses isolated test databases and synthetic handler/budget fixtures. It checks disabled admission and retry, dedicated/generic policy parity, provider readiness, queued and recovered worker non-dispatch, zero-charge finalization, and enabled controls. It does not call external providers, run live traffic, incur real charges, mutate production, or test deployed-system security.

The current sandbox did not have a `dotnet` executable or an SDK/runtime at the standard locations, so .NET compilation and test execution could not be verified here. This limitation must be disclosed with the PR validation summary; no test pass is claimed until CI or a suitable local SDK executes the suite.
