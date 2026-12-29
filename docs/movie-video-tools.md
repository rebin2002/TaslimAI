# Movie Studio video editing tools

Open **Video editing tools** on the Quick Movie or Full Movie start page, or open the editor on a finished Quick Movie. Choose a workspace video or upload an SDR MP4. The editor exports a copy. It leaves project settings, source clips and voice approvals intact.

## Export behavior

| Tool | Behavior | Audio |
| --- | --- | --- |
| Reframe | Position a crop in 9:16, 1:1, 4:5, 4:3 or 16:9 | Keep first audio track |
| Upscale | Lanczos resize with light sharpening to 1080 or 2160 pixels on the short edge | Keep first audio track |
| FPS boost | Scene-aware frame blending at 30, 48 or 60 fps, above the source rate | Keep first audio track |
| SDR to HDR | Convert assumed Rec. 709 to BT.2020 with 10-bit HLG and HEVC. Clipped highlights stay clipped. | Keep first audio track |
| Remove background | Key a green or blue screen to transparent WebM. Owner trials also support AI portrait matting. | Keep first audio track for keying. Portrait trials use silent video. |
| Edit video | Owner trial for a prompt-based visual edit at 720p | Restore original mix |
| Extend video | Owner trial for 5, 10 or 15 additional seconds at 720p | Keep original mix and append silence |
| Depth map | Owner trial for a relative depth video | Silent |

An edit can change facial movement. Check lip sync before using it in a movie. The editor never bills a new voice or lip-sync job.

## Server processing

Signed-in exports use the existing assembly runtime with `MovieFinalAssembly__Enabled=true`. Confirm that FFmpeg and ffprobe are installed and that the build supports zscale, libx264, 10-bit libx265, libvpx-vp9, AAC and libopus. Input limits are 24 MiB, 30 seconds, and 1920 × 1080 or the portrait equivalent. Output is limited to 64 MiB. Server exports process one clip per API instance at a time with a 24-second time budget. Test long clips and 4K on the intended host. These operations consume CPU and bandwidth even though they make no paid API calls.

## Owner trials

Leave `MovieVideoTools__OwnerPreview` unset to keep all paid submissions disabled. To enable trials, set it to `true` in an environment with private S3-compatible storage, a running model-test monitor and shared data protection keys. Existing owner permissions, `OwnerModelTests__Enabled`, provider pauses and `OwnerModelTests__DailyLimitUsd` apply. No customer credit purchases or deductions are connected.

- Edit and Extend use the existing `ProviderRouting__Seedance__ApiKey`. Standard uses Seedance 2.6 Flash and Pro uses Seedance 2.6. Sources must be 4–30 seconds, 16:9 or 9:16, with at least 480 pixels on the short edge.
- Portrait and depth require a separate `MovieVideoTools__MediaKitKey` for the Singapore endpoint.
- A quote lasts five minutes and binds the owner, source bytes, request and price. Confirmation reserves budget before submission. Retrying the same confirmation reuses the job ID. Check recent edits before requesting a fresh quote after an interrupted submission. A failed submission can still count against the daily budget.
- The supplier receives a 30-minute signed GET for a silent reference. Edits and extensions also stage the original privately for local audio composition. The monitor deletes staged objects after terminal processing. Consider a one-day bucket expiry on `private/editor-staging/` for abandoned uploads. Keep `private/owner-video-edits/` private and outside that rule. Recent edits lists the owner's latest 30 jobs.

## Verification before live use

Run the MovieVideoToolsTests and VideoToolTrialTests suites on Linux with FFmpeg and ffprobe installed. The tests use generated clips and simulated upstream responses. Check the account's current rates and permissions before any live confirmation. Estimates and budget reserves in `VideoToolOrder.Price` use separate reference-video and MediaKit rates. They are estimates and do not reconcile invoices. Verify access to the signed link, output format and duration, lip sync, multilingual dialogue and action effects on an approved test clip before broader release.

- [Seedance video editing and extension](https://docs.byteplus.com/en/docs/modelark/seedance-2-6)
- [ModelArk rates](https://docs.byteplus.com/en/docs/modelark/model-pricing)
- [MediaKit rates](https://docs.byteplus.com/en/docs/byteplus-vod/ai-mediakit-pricing)
- [Portrait matting](https://docs.byteplus.com/en/docs/byteplus-vod/ai-mediakit-create-a-portrait-matting-task)
- [Video depth estimation](https://docs.byteplus.com/en/docs/byteplus-vod/ai-mediakit-video-depth-estimation)
