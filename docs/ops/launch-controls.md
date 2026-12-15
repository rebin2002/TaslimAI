# TaslimAI launch controls and rehearsal

Review these changes after [phone registration](whatsapp-registration.md). Keep customer charging, paid code delivery, public Free dispatch and automatic renewal off until each release decision is recorded. All test prices and verification messages are synthetic.

## Phase 1 • Free credits and provider exposure

- Verify the phone claim and the new user, personal workspace and first allowance commit together. With registration required, the public Free PostgreSQL ledger checks the authenticated user's claim at reservation and again before dispatch. The email confirmation check is separate. A WhatsApp code never confirms an email address. The current email confirmation endpoint is restricted to administrators. Before opening Free access, either provide a customer email confirmation path or explicitly approve the phone-only Free policy. Rehearse the latter in isolation with `PublicFreeTier__RequireVerifiedPhone=true`, `PhoneRegistration__Required=true` and `PublicFreeTier__RequireConfirmedEmail=false`. Check that unverified accounts are blocked and email status and administrative privileges stay unchanged.
- Install the reviewed reservation migration on a disposable database first. Where qualification tables already exist, compare the schema and reconcile existing money records before rollout. Never replace an existing table to make a migration pass. Roll back application code while retaining tables, receipts and phone claims. The spending migration locks all three tables during a downgrade and refuses to remove any populated ledger. Only rehearse database downgrades on disposable copies.
- Rehearse races, duplicate requests, unknown receipts and late reconciliation. A verified final cost replaces the estimate. Confirm global, user and workspace ceilings with Finance. The HTTP gate still blocks public Free provider dispatch pending trusted final receipts. Do not open the legacy generation path as a workaround.
- The renewal worker requires all five switches below. On a disposable server use only fake providers and explicit limits. The switches alone do not qualify any budget for production.

| API setting | Purpose |
| --- | --- |
| `PhoneRegistration__Required` | Require phone verification for new registrations |
| `PublicFreeTier__Enabled` | Activate the public Free gate |
| `UsageControls__GuardrailsEnabled` | Apply the configured usage controls |
| `GenerationBudget__Enabled` | Apply the configured job and workspace budgets |
| `Billing__RenewVerifiedFree` | Opt in to periodic monthly allowance renewal |

Every five minutes the worker evaluates up to 100 due subscriptions. A verified sole owner with one personal workspace may receive the current month's grant. The worker skips paid, inactive, archived, ambiguous, cancelled and unverified cases. It preserves the original monthly anniversary and grants no missed months. Test end-of-month dates, duplicate execution and cancellation. Review excluded older accounts separately. Provide a signed-in verification path and decide eligibility before granting older accounts credits. Never bulk assign phone claims or repeat initial grants.

## Phase 2 • Wayl checkout and reconciliation

The server calculator accepts an approved integer IQD price for the exact active plan, USD catalog price and included credit count. Set the following under `WaylPricing__Plans__<code>__` for each reviewed plan in staging only. Use lowercase pro, ultra, mega or business.

| Suffix | Value |
| --- | --- |
| `AmountIqd` | Approved positive whole Iraqi dinars |
| `CatalogUsd` | Current published monthly USD amount |
| `IncludedCredits` | Current monthly grant |
| `ValidFrom` | Inclusive ISO 8601 timestamp with UTC offset |
| `ValidUntil` | Exclusive ISO 8601 timestamp with UTC offset |

Missing or expired approvals and catalog changes must stop checkout before a request to Wayl. Run the simulated hosted checkout, signature, replay, refund and settlement tests. The adapter stays in test mode and the live provider is disconnected. Before launch verify durable event deduplication across replicas, amount and currency verification, subscription activation, cancellation, refunds, settlement differences and daily reconciliation in an approved sandbox. Resolve mismatches before granting credits. A browser redirect is insufficient proof of payment.

## Phase 3 • Recovery, monitoring and customer notices

1. Record the migration version and aggregate counts from a disposable source at the backup boundary. Take a consistent backup and restore it into an isolated target with outbound provider access disabled. Keep the hash key separate. Keep all application workers and sends stopped.
2. Run `psql -X -v ON_ERROR_STOP=1 -f scripts/check-launch-restore.sql` on the recovered target. Compare returned counts with the matching source snapshot. Check retention of the original phone key identifier and run synthetic registration and ledger replay tests. The script tests database invariants. It cannot prove possession of the secret or recovery of file storage.
3. Run `psql -X -v ON_ERROR_STOP=1 -f scripts/launch-health.sql` with a read-only role. The queries return counts only. Verify alerts in staging and assign the escalation contact before enabling delivery.
4. Rehearse restoring a recent approved backup and private object storage. Record the backup time, restore duration, last recovered transaction, discrepancies and rollback decision. Reconcile provider activity after the backup boundary before resuming traffic. Document independent security review and recovery sign-off.

| Monitoring signal | Initial response |
| --- | --- |
| Attempts approach the daily cap, unconfirmed sends or exhausted challenges spike | Review ARQAM routing and spend. Set the send cap to zero if necessary and keep registration verification required. |
| Overdue Free periods increase | Separate older unverified owners from worker failures. Check renewal logs and period history before retrying. |
| Unknown costs or aging holds | Reconcile final provider receipts. Release only a proven undispatched hold. |
| Wayl mismatches or aging pending payments | Reconcile the signed event, provider lookup and local reference. Keep fulfillment on hold. |

Before launch approve and publish notices in supported languages covering WhatsApp delivery, the verification provider, keyed phone records, retention after closure, erasure, reassigned numbers and appeal options. Confirm terms, Free limits, paid pricing, refund and cancellation rules, and support contact details. Test accessible error messages for failed or delayed codes. No contact address, retention period, budget or retail IQD price has been selected here.
