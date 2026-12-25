# Phase 4 provider selection

Open **Account → Admin Center → Provider selection** as the confirmed admin whose immutable subject is configured in `Security:PlatformOwnerSubjectId`. A workspace owner or a general administrator cannot read or update the rules. The settings apply to the entire installation. They contain no keys or editable URLs.

## First use

1. Apply `20261215210717_AddOwnerProviderRouting` before deploying the new API and workers. Keep older workers out of queues once rules are active. The panel starts in **Default** for every activity, preserving each studio's existing configuration. No provider registration, model price, account entitlement or balance is created by enabling this UI.
2. Start with one activity. Choose a mode, allow compatible models and set a quality score and priority between 0 and 100 for each. A higher priority wins a tie. Configure the maximum USD per request and per UTC day and month. Each limit applies across all users of that activity.
3. Enter trial costs in USD for the same workload on each model and select **Preview selection**. This evaluates the draft against current tracked exposure and health. It never makes provider calls or persists trial prices. Final admission requires a server price, credentials, feature flags, capabilities, access, project approvals and the existing cost controls.
4. Save the rule. A stale revision returns HTTP 409. Discard the draft and refresh before making a new edit. The audit log records the owner, activity, revision and changes to the mode, enabled count, caps and pin.
5. Use **Paused** for one activity or **All activities → Paused** to block new routed submissions. Selecting **Default** in All activities restores each individual rule. An already submitted request can still cost money. Allow the original provider to finish or recover it by its durable ID. A paused lane does not cancel a supplier task or authorize a second paid attempt.

## How decisions work

| Mode | Choice |
| --- | --- |
| Default | Existing behavior. No additional routing budget or tracking. |
| Economy | Lowest eligible provider cost, then highest quality. |
| Smart | 40% owner quality, 25% monthly success rate, 25% relative price and 10% owner priority. Price scores are proportional to the cheapest eligible cost divided by the candidate cost. A new route starts with a 90% reliability assumption. |
| Premium | Highest quality, then reliability. |
| Manual | Only the pinned model may run. |
| Paused | Block new dispatches. |

Managed selection excludes unpriced, zero-cost and unavailable routes. A model below its success threshold after five finished attempts in a UTC month is excluded. To retest, investigate the failure, then temporarily lower the threshold for that activity. The sample resets at the next UTC month. Latency is informational. A policy or price change can require fresh approval. An unreachable or unsuitable model may stop the request. The router does not silently resubmit paid work to another supplier.

## Optional Economy Render in Movie Studio

The account preference starts off for everyone. Saving it only asks Movie Studio to look for a lower quote. The regular quote stays selected for each shot. Routing mode **Economy** never supplies customer consent for a delayed render.

Movie Studio can offer a separate 1080p price only when the account has opted in, the managed movie rule permits the route, the provider supports the approved first frame and shot prompt, and the customer maximum is lower. The user must select that price and confirm the wait of up to 72 hours. The server checks the account again before dispatch. A retry needs a fresh confirmation. Turning it off does not cancel an already submitted job.

Native audio remains part of the regular quote and confirmation. A shot that requires native audio cannot be switched to a delayed silent render. Owner quality priorities apply to real-time routes.

**Availability** — The reserved route `sandbatch/magi-2` is unavailable. This change registers no network adapter. Sand's [batch format](https://platform.sand.ai/docs/batches/) uses the [native generation body](https://platform.sand.ai/docs/create-generation/), which supports image references but has no first-frame role. [Ark first-frame input](https://platform.sand.ai/docs/ark-generations/) is a separate interface. Keep the route unavailable until exact frame input and durable, restart-safe long polling are supported and tested. No environment variable or owner rule alone can enable dispatch in this version.

## Coverage and server configuration

| Activity | Adapter and limits |
| --- | --- |
| Chat | Shared assistant across departments that use the same chat backend. OpenAI, Gemini and DeepSeek for eligible text. Attachments stay on a compatible OpenAI model. The new adapters return one buffered response through the existing event stream. |
| Document, Presentation, Research writing, Academy, Social and Movie planning | Separate rules for each. Models must support the required response format. DeepSeek is limited to ordinary chat. Research keeps the model identified by the server quote for the report stage. |
| Research web search | The existing OpenAI search adapter has its own rule. A supplied-files-only job skips web search. |
| Images | The existing OpenAI adapter supports multiple priced model profiles. A movie reference requires image-input pricing and a permitted source. |
| Voice | OpenAI or Azure Speech, limited to compatible language, text length and output format. |
| Music | Mubert or Stable Audio. Existing music owner-margin evidence and dispatch safeguards still apply. |
| Movie video | Approved production shots compare compatible priced adapters. Other video paths retain their original selections and must pass the policy. The direct BytePlus Seedance adapter is opt-in for native 720p Standard shots of 4–10 seconds with an approved first frame matching 16:9 or 9:16 and the shot prompt. Dialogue is separate. It cannot confirm remote cancellation. Runway's existing profiles are unchanged. |
| Movie dialogue, movie sound and private voice enrollment | The existing configured adapters and voice identities are preserved. Limits and approval rules can block them. No substitution of a cast voice, unpriced adapter or new enrollment service. |

Use server-side secret storage. Each service also needs its existing studio feature switches. Do not put credentials into the web bundle, source tree, trial costs or owner input.

- Text uses `Ai:Models:<model-id>` with a unique model identifier, provider key, supported capabilities, context size, positive input and output prices per million tokens, nonnegative cached price, pricing version, source and effective UTC time. For `gemini` and `deepseek`, set `ProviderRouting:<provider>:Enabled` and `ApiKey` only after verifying the account, model permissions and data handling. Configure streaming support consistently with the chat adapter.
- `ProviderRouting:ImageProfiles` supports additional OpenAI models using `Model`, `PricingVersion`, `PricingSource`, `PricingEffectiveDateUtc` and a complete `Pricing` object matching Image Studio. Only add models compatible with the current image payload and token estimate.
- `ProviderRouting:VoiceProfiles` uses the voice option fields. Set distinct provider/model pairs, supported languages, a pricing version and USD rate per million characters. `ProviderRouting:MusicProfiles` uses the music fields and the existing generation cost configuration. A provider/model pair must occur only once per activity. Additional profiles inherit studio defaults and must keep the underlying feature enabled.
- Direct video requires `MovieVideo:Enabled`, `ProviderRouting:Seedance:Enabled` and `ProviderRouting:Seedance:ApiKey`. Register verified, conservative USD bounds in the existing movie capability pricing table for `byteplus` and `dreamina-seedance-2-5-260628` with the exact approved profile. No sample supplier price is seeded. Verify input rights, regional access, model availability, output format and rate limits with the supplier before enabling. The first-frame-only path rejects a missing frame, a ratio mismatch or conflicting prompt flags. The adapter never sends its authorization header when retrieving the result.
- If only one eligible adapter is present, the policy controls whether that adapter may run. The panel cannot add a new provider integration. Local exports and assembly do not require a provider.

## Cost interpretation

The department ledger reserves a conservative estimate just before dispatch. A known positive reported cost replaces that estimate. An incomplete result, ambiguous submission or missing receipt retains the reservation. The daily and monthly views use the start date of the dispatch. Separate rules can cover different stages of one project. Reconcile totals with actual supplier invoices and the usage ledger. The routing figures exclude unmanaged activity, tax, payment fees, storage and other overhead.

Target price equals cost multiplied by one plus markup divided by 100. A $0.20 provider estimate with 30% markup gives $0.26 and a 23.08% pre-fee margin. The margin floor checks this target. Approved Movie production uses the configured markup in its confirmation quote. Other studios keep existing customer billing and credit rules. A target margin cannot guarantee profitability on a subscription.

## Release checks

- Run the provider routing and adapter tests on SQLite and an isolated PostgreSQL database. Test a pair of competing workers, an exhausted cap, stale edits, a missing rate and a disabled provider.
- Run the studio regression tests, UI tests, TypeScript validation and lint. Check the owner and general-admin views separately. Confirm the emergency pause blocks a new request and preserves an earlier paid task.
- Exercise previews and simulated HTTP responses before any separately authorized live trial. Compare the first real provider invoice to the reservation and target before broad activation.
- For rollback, pause routed work, reconcile submitted tasks, and restore Default where appropriate. Keep the additive migration for history. Its down migration drops the routing history and should only be used on disposable data.
