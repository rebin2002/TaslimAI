# Owner AI Model Testing Center

Open Account → Owner Admin Center → AI Model Testing Center. The server requires both the active administrator policy and the configured platform owner subject. The link appears after the owner routing check succeeds. The dedicated path is /account/admin/model-tests.

## Running a test

1. Pick a prompt or use the action example. Save your text separately. Benchmark history keeps a prompt fingerprint without the text.
2. Select models and review duration, aspect ratio, audio and provider resolution. Select all includes eight models when both providers are configured. Sand AI MAGI-2 uses online 1080p. The seven BytePlus models, including Seedance 2.6 Flash, use 720p. Different resolutions affect the comparison.
3. Review the estimates for each provider. This step makes no paid calls. Each signed quote binds the current owner, input and price schedule for five minutes.
4. Confirm only if you want one paid submission per selected model. Never assume a failed or timed-out job was free. Check the provider dashboard before authorizing another run.
5. The newest 30 comparisons appear in history. A background monitor checks existing receipts and stores MP4 files privately. Use blind review, ratings and optional provider statement costs to compare the outcomes. The markup simulator does not change public prices.

## Prompt length

The editor keeps the complete draft, including text beyond 5,000 Unicode code points. Expand the editor to inspect the ending. Shorten any over-limit prompt before reviewing costs. The same limits apply to new comparisons and paid retries. No request is split or truncated.

The server publishes each model’s effective limit and rechecks it before reserving the batch and at submission. If a provider lowers a hard limit, set `OwnerModelTests__PromptLimits__<model-id>` to that positive integer. A malformed override blocks that model. Overrides cannot raise the 5,000-character ceiling.

[Sand v2](https://platform.sand.ai/docs/create-generation/) permits 15,000 code points. [BytePlus](https://docs.byteplus.com/en/docs/modelark/create-video-generation-task-api) recommends 1,000 English words or 500 Chinese characters. The editor estimates these using Latin words and Han characters and shows a nonblocking advisory for Seedance.

## Release controls

- Seedance 2.6 Flash uses `dreamina-seedance-2-6-flash-261215`. At 720p the regular rate is $4.70 per million tokens ($0.5076 for five seconds). An eight-model five-second test estimates $5.8216 before discounts. Enter the actual supplier charge separately if a promotion applies.
- Owner tests are independent of customer routing. To offer Flash to customers, enable it under Provider selection → Movie · video, choose the quality priorities and review the markup. Customer quotes use the regular rate for the chosen resolution, including $5.20 per million tokens at 480p and $4.20 at 1080p. Flash supports 4–30 seconds and excludes 4K.

- The center uses the existing server-only ProviderRouting__Seedance__ApiKey and SAND_API_KEY. The configured indicator checks for a key and storage. It cannot verify vendor access, account funding or quota.
- OwnerModelTests__Enabled=false disables new submissions. All activities → Paused and Movie · video → Paused block new tests. Existing receipts can still finish.
- OwnerModelTests__DailyLimitUsd defaults to 30 USD per UTC day. This is an independent admission limit for owner tests across both providers. Each Seedance clip reserves the estimated cost plus 10%, rounded up to cents. MAGI reserves the quoted per-second cost. Failed and uncertain jobs retain their reservation until the next UTC day. This guard does not cap the provider bill or track prepaid balances.
- The [BytePlus price table](https://ai.byteplus.com/ark/region:ap-southeast-1/docs/model-pricing) lists tariffs by model ID. At 1280 × 720 and 24 fps, the estimate uses 21,600 tokens per second. Usage-based values use returned completion tokens at list rates. [Sand AI online pricing](https://platform.sand.ai/docs/model-pricing/) is based on delivered duration. Neither calculation includes negotiated rates, taxes or savings plan discounts. Check rates when changing versions.
- The owner confirmation is the only create path. Receipt polling and download retries never create jobs. A missing create receipt becomes an uncertain outcome after two minutes. Automatic retrieval ends after 24 hours. For reconciliation use the comparison time and model in the provider console.
- No customer routing, subscription credits, public model options or Economy Render settings change. The same private storage lifecycle as other private clips applies. Benchmark observations and owner review evidence use the existing tables. No new database migration is required.

## Investigating stopped clips

- Select **Check original status** on a saved clip. Taslim accepts only an owner-scoped measurement ID and checks the stored receipt with a single supplier GET. It updates the diagnostic snapshot without downloading media, reopening the test, changing its reservation or creating a generation. Expired or missing receipts cannot be reconstructed. A lookup failure leaves the previous result intact.
- The owner sees the provider status, a bounded error code when available, a local explanation and suggested action. Raw messages, task IDs and signed URLs remain private. A generic code may require supplier support.
- A provider charge requires an explicit USD debit on the receipt. Otherwise it remains unconfirmed. For stopped clips use **Record a statement charge**. For playable clips use the rating form. A manual zero means a verified zero. Clearing the field removes the manual amount.
- **Prepare paid retry** restores the model and settings. Supply the exact original prompt if it is no longer in the editor. The server checks its full fingerprint before issuing a fresh one-model quote. Only **Confirm paid retry** creates a new, separately budgeted comparison. Uncertain outcomes require reconciliation first.

## Sorani reference tests

Only the owner sees the separate MAGI-2 panel when the API service has KURDISH_TTS_KEY, SAND_API_KEY and private storage. Set keys on the server only. The standard eight-model comparison remains text-only.

- Preview a plain Sorani line with Zana or Bahar. Preview uses KurdishTTS V6 character quota and sends no video request. Changing dialogue discards both previews. Use 2–10 seconds of audio, no longer than the selected shot.
- The owner can play the exact WAV before reviewing the quote. The signed 30-minute preview binds the owner, voice and audio. Each five-minute video quote covers a single selected voice and the matching WAV. Confirm each paid shot separately.
- After confirmation the API saves the reference privately, uploads it as a Sand asset and submits the visual direction with that audio reference. Keep the spoken line out of the visual direction when testing whether MAGI-2 follows the audio alone. Taslim runs Method 2 on the private files after the original downloads. No external lip-sync service is involved. Failure to send a reference prevents the video submission.
- Compare each saved WAV with the untouched generated MP4. A reference guides generation and does not guarantee an identical voice or exact synchronization. No automatic paid retries. Check uncertain receipts before another submission. The estimate covers MAGI-2, with speech deducted from the separate TTS allowance.

### Method 2

Select a centered, single-speaker close-up. The voice preview duration guides the default direction. After each Sorani render, TaslimAI attempts to create a second private MP4 with the KurdishTTS speech and locally adjusted picture timing. Switch between Method 2 and MAGI-2 original in Comparisons. Blind review uses the original. Ratings remain per test. For a saved test choose **Apply Method 2**. Repeating this step reuses an existing output and never submits a generation.

The API image includes Python 3, NumPy and FFmpeg. A bounded worker compares the two soundtracks, checks mouth-region contrast around likely closures and retimes H.264 packets while preserving their contents and duration. Only quiet gaps and padding may change in the reference speech. This is approximate. It cannot create a missing mouth shape or correct mispronunciation in the WAV. A poor match, unsupported media or processing error leaves the original available. **Retry timing only** uses the same stored files. No change to customer routing or pricing.

When MAGI-2 changes the opening or skips a pause, the worker can match the last phrase independently. A sufficiently long, consistent match produces **Method 2 · Partial match**. The preview includes both spoken parts at their recorded speed. It can shorten quiet gaps and stretch the opening frames, so review the opening closely. The private preview has a separate storage key and download name. It never replaces a full match. If neither check passes, only the original is available. Use **Retry timing only** on older results after a timing update.
