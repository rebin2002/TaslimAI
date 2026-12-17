# WhatsApp verification for new TaslimAI accounts

The registration endpoint creates the first personal workspace and its Free grant. When verification is required, both wait for a valid six-digit code tied to this mobile number, address and challenge. Sign-in and recovery for existing accounts stay unchanged. No existing account receives a phone claim automatically. Login identifiers remain email and password.

## Before enabling

1. Back up the database and rehearse the additive migration on a disposable copy. Deploy the API and Web together. Keep public Free generation and customer charging independently gated.
2. Use the dedicated TaslimAI ARQAM project. Confirm in the provider dashboard that it sends only through WhatsApp, with SMS fallback disabled. The [OTP endpoint](https://otp.arqam.tech/apidoc/#send-otp) does not select the channel per message. Never reuse another project's credentials. Confirm provider spend limits and destination coverage. This integration sends no end-user IP field.
3. Configure the following on the API server only. Reuse the existing project variables without copying its API key. Keep secrets out of browser variables, source control and request logs.

| Setting | Effect |
| --- | --- |
| `PhoneRegistration__Required` | Defaults to false for staged rollout. True requires verification, even when delivery is unavailable. |
| `ArqamOtp__Enabled` | Set true to allow this provider. Registration still requires a separate rollout decision. |
| `ArqamOtp__WhatsAppOnlyConfirmed` | Set true only after verifying the project's routing. |
| `ArqamOtp__ApiKey` | Dedicated provider secret. Keep the existing key on the API service. |
| `PhoneRegistration__HashKey` | Sealed stable random key. Generate at least 32 random bytes and encode as base64. Keep it recoverable separately from database backups. |
| `PhoneRegistration__DailySendLimit` | Positive, approved maximum attempts per rolling 24 hours across instances. Zero disables sending. |

The three ARQAM settings alone leave verification and delivery off. When an `ArqamOtp` section exists, it controls both the key and the channel confirmation. Missing or disabled settings prevent sending even if older provider values exist under `PhoneRegistration`. A disabled provider never removes an active verification requirement.

4. In staging verify a missing key blocks registration with no user or grant. Test a provider-approved number only with permission to send. Test another email for the same phone, an incorrect code, a replay, an expired code, a failed delivery and a concurrent submission. Check one user, one workspace, one claim and one initial grant. Confirm no SMS appears in the provider log. Test real ingress capacity since the existing registration limiter also applies to code requests.
5. When the release is approved, deploy the same safeguards and verify the registration form from an ordinary account. If delivery fails, keep verification required and set the daily send limit to zero. Turning off the requirement reopens email-only registration.

## Data and limits

The API accepts international numbers, converts them to E.164 and sends a code over HTTPS. The database keeps keyed hashes for the phone, normalized email and challenge proof. The code expires in five minutes or after five incorrect guesses. A resend invalidates the previous code. A number or email can request up to five attempts per rolling day with a one-minute cooldown. Failure and timeout consume the send allowance. Challenge rows older than a day are pruned at the next eligible send. Successful claims persist independently of the login to prevent grant recycling. Before public release define the retention, erasure and reassigned-number process and disclose it in the privacy notice.

Do not change the hash key without a migration plan. The service checks the existing key identifier and blocks new claims on mismatch. An API key can be rotated independently. A number check cannot identify a person who controls several numbers. Confirm the allowed provider budget separately from Free credits.

## Changing the shared limit

Open **Account → Admin Center → WhatsApp registration codes** as the configured platform owner with an active, confirmed admin account. Refresh the counters, enter a positive whole number, review the effect on delivery and ARQAM costs, then confirm. The panel shows attempts over the previous 24 hours, remaining attempts and the five most recent changes. An increase allows additional sends immediately. Reducing the limit to or below current usage stops new sends until usage falls below the limit. Changing the limit preserves all prior attempts and the individual safeguards.

The first limit comes from the API configuration. After the first edit, the shared database setting overrides a positive server limit. Setting the server limit to zero still stops delivery. Restoring a positive server value resumes the stored owner limit. Review that value when restoring from a backup. A rollback to a version without the panel uses the server setting, so match the server limit to the last approved value before rollback. Keep the settings table, audit history, challenges and phone claims intact.
