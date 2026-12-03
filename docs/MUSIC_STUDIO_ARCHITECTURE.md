# Music Studio Architecture

Music Studio is a provider-independent foundation for creating, reviewing, and privately reusing generated music at `/create/music`. It adds the `music.generate` job type and the `music` Asset type path on top of the existing Taslim asynchronous generation, Asset Library, project, private storage, authentication, authorization, and zero-customer-charge accounting foundations. The workflow is complete even when no music provider is configured: the request is validated, queued, tracked, and then ends in a safe provider-unavailable state without exposing provider, model, storage, or cost internals to the user. The existing job and Asset boundaries are reused rather than duplicated.[1] [2]

## User workflow

An authenticated user provides a music description, purpose or use case, genre, mood, duration, instrumental or vocal preference, language, an optional project, and optional additional instructions. The browser sends only this bounded, user-facing request to `POST /api/music-generation/jobs`. The API returns an accepted Generation Job snapshot without provider or model fields. The browser polls the existing job snapshot endpoint until the job reaches a terminal state.

A successful provider execution returns a private music file. The worker stores that file through the configured local or S3-compatible private storage adapter, creates one `GenerationJobOutput`, and publishes one `music` Asset in the selected workspace and optional project. The completed result contains only safe playback metadata such as the Asset ID, title, format, duration, vocal preference, and language. The browser uses the authenticated Asset download endpoint for both inline playback and download. Asset authorization remains server-side.

A missing or disabled provider does not create a simulated track. The job fails asynchronously with `MUSIC_PROVIDER_UNAVAILABLE`, and the user sees only a localized message explaining that Music Studio is temporarily unavailable. Failed and cancelled jobs publish no Asset.

## Server boundaries

The backend is organized into five small boundaries.

| Boundary | Responsibility |
| --- | --- |
| `MusicGenerationRequestValidator` | Enforces bounded descriptions, purpose, title, instructions, supported genres, moods, durations, vocal preferences, and languages before queueing and again before execution. |
| `IMusicGenerationProvider` | Defines the provider adapter contract. Providers receive normalized user intent and return validated audio bytes plus internal usage metadata. The registered Mubert and Stable Audio adapters are disabled until server-only credentials are configured. |
| `MusicGenerationJobHandler` | Deserializes and validates job input, resolves the configured provider, validates output content type and size, creates safe metadata, and returns a `GeneratedFileArtifact` plus `GeneratedAssetDescriptor`. |
| `GenerationJobWorker` and `GeneratedAssetPublisher` | Claim and execute jobs, monitor cancellation, persist outputs, store private files, publish Assets, complete or fail usage accounting, and clean up uncommitted files. |
| `MusicGenerationController` | Authenticates the request, applies CSRF protection, validates workspace and project ownership through the shared job service, runs zero-cost preflight accounting, and creates the `music.generate` job. |

Provider adapters must not write to the database, choose a workspace, publish Assets, or expose raw provider payloads. They return audio content through `MusicProviderResult`. The handler owns content validation and publication descriptors. This keeps future providers replaceable and prevents provider-specific assumptions from entering the browser contract.

## Job lifecycle

The lifecycle is the existing durable Generation Job lifecycle: `Pending`, `Queued`, `Running`, and one terminal state of `Succeeded`, `Failed`, or `Cancelled`.[1] `music.generate` is included in the shared supported job type set. The worker reports progress during validation, provider execution, output validation, and publication. Cancellation is cooperative for running work and immediate for pending or queued work. A cancellation before dispatch keeps the ordinary `MUSIC_CANCELLED` outcome. A dispatched request with an unconfirmed outcome uses `MUSIC_CANCELLED_UNCONFIRMED_SUBMISSION`. A cancellation after confirmed generation but before delivery uses `MUSIC_CANCELLED_UNDELIVERED_OUTPUT`. Both require checking the original job.

The job input JSON stores only normalized user intent. It does not store credentials, provider responses, storage keys, or raw audio. The normal job DTO intentionally omits provider and model values. Internal provider and model values remain on the server-side Generation Job and usage ledger where existing administrator-only reporting can inspect them.

## Provider status and extension path

The registered adapters target two independent provider contracts behind the same Taslim interface. Mubert submits a bounded request, polls its track resource, and downloads its temporary URL. Stable Audio submits `multipart/form-data` to `POST /v2beta/audio/stable-audio/text-to-audio`, receives a generation ID with HTTP 202, polls `GET /v2beta/audio/results/{id}`, and consumes the binary result immediately. The durable Taslim worker remains the outer asynchronous execution and provides lease renewal, stale-worker protection, cooperative cancellation, and idempotent job creation; the Stable Audio adapter adds bounded transient retries and bounded provider polling. No callback route is added because the current provider contract is already safely represented by polling.

Each adapter checks `MusicGeneration:Enabled`, its provider key, and server-only credentials before making any request. Stable Audio additionally validates the configured HTTPS base URL, model (`stable-audio-3`), and output format (`mp3` or `wav`). It applies the linked job cancellation token, a bounded overall timeout, bounded transient retries, a bounded polling count, and a bounded streamed output download. Neither adapter fabricates a remote cancellation request: cancellation stops Taslim polling cooperatively and the shared worker marks the job and usage transaction cancelled.

The default development and production configuration registers both adapters but leaves `MusicGeneration:Enabled` false and credentials empty. When enabled, Stable Audio returns only bounded audio bytes, a supported MIME/format pair, requested duration metadata, latency, and safe administrator-only metadata. The default configuration estimates 26 credits per generation at $0.01 per credit. The adapter records a tariff-based actual on successful delivery only when the model is `stable-audio-3` and configuration matches its recognized 8-credit tariff at $0.01 per credit. With the default 26-credit configuration, the $0.26 remains an estimate and actual expense requires account-specific reconciliation. The provider response does not include billed credits. These internal amounts do not change the customer charge. No raw provider response, API key, or storage key is persisted or logged. The server-only configuration keys are `MusicGeneration:StableAudioApiBaseUrl`, `StableAudioApiKey`, `StableAudioModel`, `StableAudioOutputFormat`, `StableAudioPollIntervalMilliseconds`, `StableAudioMaxPollAttempts`, `StableAudioMaxRetryAttempts`, `StableAudioRetryBaseDelayMilliseconds`, `StableAudioCreditsPerGeneration`, and `StableAudioUsdPerCredit`.

The foundation supports `audio/mpeg`, `audio/wav`, `audio/ogg`, `audio/mp4`, `audio/aac`, and `audio/flac`. A provider that returns another format must be rejected until the format is intentionally added to the server allowlist and the browser playback path is tested. Both adapters request and accept only `mp3` or `wav` and currently default to `mp3`. Before publication, the shared inspector enforces non-empty bounded bytes, MIME/format agreement, and a matching MP3/WAV/container signature; duration remains the requested duration because the existing provider contract has no safe decoder dependency.

## Assets and private storage

Music output uses the existing generated-file publication pipeline.[2] A successful job creates one `StoredFile`, one `GenerationJobOutput`, and one `music` Asset. The Asset stores the logical name, type, workspace, optional project, source job, MIME type, and safe music metadata. The underlying file remains private. Local development uses the configured local storage adapter; production requires the existing S3-compatible private storage configuration and never falls back to ephemeral application disk when that configuration is incomplete.

The Asset controller authorizes the workspace member before opening the private file. Inline requests are allowed for audio content so an authenticated `<audio>` element can play a completed track. Download requests retain the existing attachment behavior. The browser receives an opaque Asset URL and no storage key or storage-provider detail.

## Projects and authorization

The create endpoint accepts an optional project ID. The shared `GenerationJobService` verifies that the authenticated user belongs to the requested workspace and that the project belongs to that workspace. The worker and publisher use the job's server-authorized workspace and project values rather than trusting a browser-provided ownership relationship. Asset listing, playback, download, archive, restore, and metadata operations continue through the existing workspace authorization rules.

## Usage accounting

Music creation uses `UsageFeature.Music`. The controller performs a zero-dollar preflight because no customer charge is active and no production provider pricing is committed in this foundation. The Generation Job usage service creates an idempotent pending transaction with a `generation:{jobId}` request ID. A successful provider adapter may supply estimated or actual internal provider cost metadata, which is stored for administrator-only reporting. Failure and cancellation retain zero customer charge. The shared `SafeUsageChargingService` remains authoritative for the customer amount and returns zero.[3]

Normal users do not see provider, model, pricing, raw provider metadata, or storage details. If a provider is added later, its internal usage data is still limited to the existing server-authorized administration surface.

## Stable Audio error normalization

Stable Audio authentication and quota failures normalize to unavailable behavior; rate limits use an internal rate-limited category; HTTP 400/422 requests normalize to invalid request or rejected prompt when the bounded provider status indicates moderation or safety rejection; timeouts, transport failures, and exhausted polling normalize to unavailable or timeout; malformed audio normalizes to invalid output; and caller cancellation follows the shared `MUSIC_CANCELLED` path. Upstream response bodies are never copied into job messages, usage metadata, or logs.

## Localization and RTL

The `/create/music` experience has English, Arabic, and Kurdish Sorani translation keys. The existing locale provider sets the document language and direction, so Arabic and Kurdish use RTL without a separate Music Studio direction state. Labels, choices, validation messages, progress text, unavailable behavior, result actions, and safety guidance are localized. The layout mirrors the header and result heading in RTL while preserving audio controls and download actions.

## Testing and migrations

Focused API tests cover successful deterministic provider injection, private Asset publication and inline playback, workspace authorization, `UsageFeature.Music`, zero customer charge, bounded validation, and the safe unavailable-provider path. Mubert and Stable Audio adapter tests use mocked HTTP responses only and cover request construction, asynchronous completion/failure, bounded transient retries, authentication/quota/rate-limit/invalid/rejected normalization, timeout, disabled or missing configuration, malformed output, cooperative cancellation, internal cost metadata, and secret redaction. Frontend state tests cover job recognition, cancellability, safe result parsing, redaction of provider/model-shaped fields, and malformed result handling.

No database migration is required for this branch. The current domain model already contains `GenerationJobTypes.MusicGenerate`, `AssetTypes.Music`, and `UsageFeature.Music`, and the existing Generation Jobs, Assets, Stored Files, Asset representations, and Usage Transactions tables are sufficient for a single music output. Future provider-specific metadata must remain additive and server-only; it must not add provider secrets or raw payloads to the user-facing schema.

## Vocal song request contract and fail-closed capability gates

The `#708` readiness stack models a sung-song request without enabling one. A `song_with_vocals` request carries an ordered `Lyrics` section list, a `LyricsLanguage`, an optional `LyricsDialect`, and a `LyricsRightsConfirmed` attestation. Reference media is carried as `ReferenceAssets`: a media type plus a private Asset ID, behind `ReferenceRightsConfirmed`. An `instrumental` request rejects lyrics and a vocal preference rather than silently ignoring them, so a lyric is never dropped on the floor.

`MusicGenerationRequestValidator` is the source of truth for the limits the browser mirrors in `apps/web/src/lib/musicLyricsDraftPayload.ts`: 24 sections, 30 lines per section, 200 characters per line, 3,500 characters total, and 10 reference assets. The section vocabulary is `intro`, `verse`, `pre_chorus`, `chorus`, `post_chorus`, `bridge`, `outro`, `refrain`. Languages are `en`, `ar`, `ku`. Dialect tokens are `sorani`, `sorani_erbil`, `sorani_sulaymaniyah`, `iraqi_baghdadi`, `iraqi_mosul`, `iraqi_basra`, `gulf_arabic`, and `levantine_arabic`, each mapped to exactly one language. Any change to these values is made here first and then mirrored in the browser helper, not the other way round.

`MusicGenerationCapabilityCatalog.ForProvider` reports what the adapter registered in this repository actually implements, not what an upstream product page advertises: instrumental generation, sung lyrics, audio-reference conditioning, video-audio reference, authorized workspace references, authorized cover or rearrangement, and real-singer voice cloning, plus the language and dialect sets. Today every key returns `SupportsLyricsToVocals: false` with empty language and dialect sets. `suno` and `sunoapi-org`, `unconfigured`, and an empty key return an all-false set; `mubert`, `stable-audio`, and the deterministic test key are instrumental-only; an unknown key keeps the legacy instrumental path and gains nothing new.

The consequence is the reason this contract is safe to merge: modelling a dialect does not make it usable. Because the capability sets are empty, a `song_with_vocals` request for any language or dialect is rejected during validation with `MusicVocalPreferenceUnsupported`, or `MusicLanguageUnsupported` once a provider can sing but not in that language or dialect, before cost preflight, job creation, usage persistence, and any provider call. Reference assets are rejected the same way, and a rights attestation is required before an Asset ID is resolved. A client-side payload shape and an enabled provider are deliberately separate facts, and no configuration change is implied here.

### Blockers before Suno reference audio or Arabic dialects can be enabled

| # | Blocker | Current state | Required to clear it |
| --- | --- | --- | --- |
| B1 | No reviewed Suno adapter exists in this repository | `suno` and `sunoapi-org` map to an all-false capability set, so sung lyrics and both reference media types fail closed. | Implement `IMusicGenerationProvider` against a verified endpoint, then extend the catalog only for modes that adapter demonstrates in tests. |
| B2 | Reference-audio conditioning is unproven end to end | The contract carries `ReferenceAssets`, but no adapter resolves those private Asset IDs into a provider request, and `SupportsAuthorizedWorkspaceReferences` is false everywhere. | Prove server-side workspace authorization per Asset ID, bounded size and duration, and a MIME/format check on returned audio. |
| B3 | Video-to-audio reference is not an accepted input | `SupportsVideoAudioReference` is false for every key, so a video reference cannot be admitted even where extraction exists in the open Music PR family. | Land extraction plus the rights gate, then enable the capability with evidence for each media type. |
| B4 | Third-party SunoAPI.org terms are not established for multi-tenant SaaS | Public material does not settle the sublicence, redistribution, or training-data provenance position for customer content. | Legal and vendor confirmation covering SaaS redistribution and customer output ownership. |
| B5 | Arabic dialect selection has no default and fails closed | `iraqi_baghdadi`, `iraqi_mosul`, `iraqi_basra`, `gulf_arabic`, and `levantine_arabic` are vocabulary only. Arabic deliberately has no default dialect, while `ku` alone defaults to `sorani`. | A product decision on dialect discovery plus a provider that accepts each token. Do not ship a silent Arabic default. |
| B6 | Dialect output quality is unmeasured | There is no pronunciation or intelligibility evidence for any Iraqi or Gulf variety, nor for Sorani regional varieties. | A scored evaluation per dialect token against human review before any token is advertised. |
| B7 | Invisible-only lyric text reaches the billable path | `PR #773` is a deliberately red contract: `Description` and `Purpose` pass when built from Unicode bidi format controls and zero-width characters, because `string.Trim()` does not remove them and `Trim().Length >= 3` is satisfied. | Land `PR #813`, which is stacked on this contract branch and replaces the `Trim()` length gates with a visible-glyph count, then merge `#773` as the regression lock. `#773` must not be landed on its own. |
| B8 | A second, divergent lyrics vocabulary exists in the browser | The draft `PR #772` editor defines 4 section types, 12 sections, and 2,000 characters per section, while this contract defines 8 types, 24 sections, and 200 characters per line. | Reconcile `LyricsSectionEditor` onto the vocabulary above before it is wired into Music Studio. |

## Deferred work

Provider-specific lyric moderation, waveform generation, loudness normalization, transcoding, stems, multi-track projects, editing, waveform visualization, playlisting, webhook callback coordination, and customer billing remain outside this branch. Enabling the Mubert or Stable Audio adapter requires an approved provider account, credentials, private storage configuration, and the commercial release decision. Each future feature should preserve the single logical Asset boundary and add a focused representation or related entity only when the product contract requires it.

## References

[1]: ./GENERATION_JOBS_ARCHITECTURE.md "Generation Jobs Architecture"
[2]: ./ASSET_ARCHITECTURE.md "Asset Architecture"
[3]: ./USAGE_ACCOUNTING_ARCHITECTURE.md "Usage Accounting Architecture"


## Recovering a generated track that could not be delivered

A failed delivery after confirmed generation keeps the original job ID visible in Music Studio. The member can give that ID to their workspace administrator, who can escalate it to the deployment operator. The operator should confirm the requester owns the job, match its retained provider attempt to the existing operation, and check that operation’s result using a read-only provider lookup. Record whether that same track can still be retrieved and delivered through the authorized private asset path. If the operation cannot be identified or the result has expired, report that outcome to the workspace administrator and keep a fresh generation blocked. Any new spend or credit adjustment requires its own authorization.

If a create response was lost, an attempt may retain only a dispatch marker. This does not establish whether the provider accepted or billed the request. Music Studio shows the job ID and holds the job for investigation. A recovered operation ID can be used to check the existing request. Without one, record the uncertainty and escalate it for reconciliation.
