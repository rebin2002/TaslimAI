# Payment and Checkout Architecture

## Launch boundary

Wave 2 establishes a provider-independent payment foundation without enabling real customer charging. `Billing:CustomerChargingEnabled=false` remains committed in both default and production configuration, and the selected provider remains `unconfigured`. The checkout service returns `CHECKOUT_DISABLED` before it creates a session while the flag is false. No provider SDK, credential, secret, or real checkout endpoint is included.

The customer-facing billing screen is intentionally read-only. It displays the Free, Pro, Ultra, Mega, and Business plan catalog, monthly price, included credits, current plan, period renewal, payment status, and future upgrade, downgrade, checkout, and cancellation affordances. Every mutating control is disabled until a reviewed launch changes both the operational configuration and the provider decision. The Usage Ledger and Credit Ledger remain separate.

## Provider abstraction

`IPaymentProvider` owns the provider boundary. It accepts a normalized checkout request, returns a provider session reference and URL, verifies raw webhook signatures through `IWebhookSignatureVerifier`, and parses provider payloads into the internal `ProviderPaymentEvent` contract. A provider implementation must be registered only after credentials, webhook signing policy, amount/currency behavior, retry policy, customer communication, and launch approval are documented. `UnconfiguredPaymentProvider` rejects provider work by default.

`ICheckoutSessionService` is the domain-facing checkout abstraction. It persists an internal checkout session before contacting a future provider, uses a caller-supplied idempotency key, stores the provider session reference only after the provider responds, and records a safe failure reason if the provider request fails. Provider customer references are stored separately from the subscription so they can be reused across future sessions without exposing them to normal billing responses.

## Payment lifecycle data

The migration `20260924013343_AddPaymentFoundation` adds the following tables:

| Table | Purpose | Safety properties |
| --- | --- | --- |
| `ProviderCustomerReferences` | Workspace-scoped provider customer identifiers | Unique provider/customer reference per workspace; no payment details stored |
| `CheckoutSessions` | Internal checkout intent and provider session reference | Workspace/idempotency uniqueness; provider reference uniqueness; safe failure status |
| `PaymentAttempts` | Attempt-level payment state and amount/currency snapshot | Workspace/idempotency uniqueness; provider payment reference uniqueness; failed-payment reason |
| `PaymentEvents` | Verified webhook receipt and normalized event status | Provider event uniqueness; payload hash; signature-verified flag; processed/rejected state |
| `PaymentRefunds` | Refund lifecycle and provider refund reference | Workspace/idempotency uniqueness; provider refund reference uniqueness; append-only reason |
| `SubscriptionLifecycleEvents` | Append-only activation, renewal, failure, and cancellation audit trail | Historical reason and source; subscription/time indexes |
| `PaymentReconciliationRecords` | Provider-versus-local matching and mismatch queue | Unique provider object identity; pending/mismatch/resolved status |

Existing `Plans`, `Subscriptions`, `BillingPeriods`, `CreditEntitlements`, and `CreditLedgerEntries` remain the commercial and entitlement foundation. Historical subscription periods and credit movements are not rewritten.

## Webhook controls

`IPaymentWebhookService` applies controls in this order:

1. Resolve the explicitly selected provider.
2. Verify the raw payload signature before parsing or persisting the event.
3. Parse into a provider-neutral event with a stable provider event reference.
4. Reject a duplicate provider/event reference without applying domain state twice.
5. Persist the verified payload hash and bounded payload for audit and support.
6. Apply only the supported lifecycle transition, recording a rejected status and safe reason if the transition fails.

Payment-success events must match the recorded payment attempt amount and currency. Failed payment events move an active subscription to `PastDue` and append a lifecycle reason. Renewal events create a new billing period and use the canonical `included:{subscriptionId}:{periodId}` credit-grant key. A cancellation at period end closes the lifecycle at renewal rather than erasing the existing period.

## Refund and reversal controls

Refunds are idempotent by workspace and command key and are capped at the remaining refundable amount. The original payment attempt remains intact and changes to `Refunded` or `PartiallyRefunded`; the refund is a separate row with provider reference, amount, status, timestamps, and an auditable reason. If a payment attempt is linked to a credit ledger entry, the service creates an append-only credit refund movement through `ICreditLedgerService`. No payment, refund, subscription, or credit movement is deleted or overwritten to hide history.

The customer-protection principle is explicit: Taslim must not profit from a duplicate request, provider replay, amount mismatch, system failure, confusion, or unfair charge. Idempotency keys, provider-reference uniqueness, signature verification, amount/currency matching, refund caps, append-only credit movements, and reconciliation records are the primary controls.

## Future configuration and integration sequence

Before enabling charging, the operator must select and approve one provider, add server-only credentials and webhook signing configuration, register its `IPaymentProvider` implementation, set a production webhook route protected by the provider verifier, validate plan-to-provider price mapping, define customer communication and retry behavior, and run a staged reconciliation test. Only after those steps should `Billing:Provider` change from `unconfigured` and `Billing:CustomerChargingEnabled` be considered for a controlled launch.

The first production integration should create a provider customer reference, create an internal checkout session, call the provider with the same idempotency key, persist a provider session reference, and wait for a verified webhook before activating a paid subscription or granting purchased credits. Provider API responses must never be trusted as a replacement for verified webhook state. A support/reconciliation worker can populate `PaymentReconciliationRecords` and resolve mismatches with a reason; it must never silently mutate a ledger.

## Validation

The API test suite covers disabled checkout, idempotent payment attempts, failed-payment state, append-only refunds, signed webhook processing, and webhook replay protection. The web suite covers the existing regression set and the production build. EF Core migration generation and model validation must be run against the API project directly because the repository intentionally contains project files rather than a solution file.

## Finance and ERPNext

In **Account → Admin Center → Finance**, the configured platform owner can grant a confirmed TaslimAI account any combination of view access, payout reconciliation and ERPNext draft creation. Both write permissions require view access. Finance-only staff can open Finance from their Account page. The owner can revoke access from the same screen. The API checks stored permissions on each request.

### Owner profit and loss

Open **Admin Center → Finance → Profit and loss** and choose a period of up to 366 days, ending on or before today in UTC. The initial period is the current month to date. The report shows ERPNext income, expenses and net profit or loss in USD, with monthly figures for the selected dates. Open the statement in the dedicated TaslimAI ERPNext site to inspect its accounts. When ERPNext uses a ledger snapshot, its timestamp appears in ERPNext site time alongside the time TaslimAI checked the report. A successful response with no reportable balances has its own empty state. Missing access, missing configuration and an unreadable report produce separate messages.

The API reads the standard **Profit and Loss Statement** for the configured TaslimAI Company on `taslimai.frappe.cloud` and verifies that its base currency is USD. To connect it, set `Finance__ErpNext__Enabled`, `Finance__ErpNext__Company`, `Finance__ErpNext__ApiKey` and `Finance__ErpNext__ApiSecret` in the API service. The integration user needs read access to that Company and permission to run the report across its income and expense accounts. A reporting-only integration can use read-only permissions. Clearing accounts and draft creation permissions are needed only for the separate posting workflow. The owner can also sign in to the ERPNext site directly.

The P&L follows the books. Wayl settlements, customer credit balances and estimates of provider usage do not feed this report directly. Recording the associated accounting entries in ERPNext determines when amounts appear. Owner capital contributions are tracked separately from profit.

### Owner capital

Open **Admin Center → Finance → Owner capital** to see how the balance in the selected owner equity accounts changed during a period. The closing balance is cumulative through the selected end date. Review the opening balance, ordinary credits and debits, signed adjustments, net change and closing balance for each account and for the accounts combined. The reporting period may be up to 366 days. For example, an opening credit balance of USD 10,000, ordinary credits of USD 5,000 and debits of USD 1,000 produce a closing credit balance of USD 14,000 when there are no adjustments.

Configure the existing TaslimAI ERPNext connection and grant the integration user permission to read the Company, the mapped Account documents and the General Ledger with visibility of every posting on those accounts. Cost-center or other row restrictions can limit the balances ERPNext returns to the integration user. Set `Finance__ErpNext__OwnerCapitalAccounts__0` to the exact ERPNext name of a TaslimAI USD equity posting account. Add further names at consecutive indexes (`__1`, `__2`). Choose accounts dedicated to owner contributions and withdrawals. Omit retained earnings, lender accounts and equity accounts of other projects. A missing mapping produces a setup message. An account with no verified postings shows a zero balance only after ERPNext returns a complete report.

The report uses credit-positive signs. It shows opening entries and period-closing voucher movements dated inside the selected period under adjustments. Credits and debits can include corrections, transfers between owner accounts and noncash contributions. Inspect the vouchers in the native General Ledger to identify cash paid in or withdrawn. Owner loans and project expenses paid personally require their own accounting treatment in ERPNext. The report reads existing postings and does not create them.

The adapter checks the complete history of the mapped accounts through the end date so the opening balance includes prior periods. If the native report exceeds 8 MiB or its totals cannot be verified, open the General Ledger in ERPNext to review the accounts. The Taslim page withholds partial figures.

### From a collection to the books

1. The payment service matches a signed Wayl payment event to its local attempt and independently verifies the provider reference, IQD amount, currency, completion time and availability of funds. The payment and its Finance receipt commit together. The Finance list starts with qualifying new collections. Public checkout activation is a separate integration step.
2. Open the collection in Finance and enter the documented exchange rate in **IQD per USD** and its source. The draft uses the provider's completion date in UTC. Confirm this date against the accounting period during ERPNext review, especially for collections near local midnight. The draft debits the USD Wayl clearing asset and credits the USD customer-advances liability. This records money collected for future services. Service delivery and revenue recognition are separate events.
3. The ERPNext document uses the same immutable payment identity on every retry. Taslim verifies the company, amounts and both journal lines before linking the draft. If a response is interrupted, retry with the original rate and source. A conflicting document requires investigation in ERPNext.
4. On receipt of the Wayl settlement report, enter the matching statement line reference, payout date, net IQD and fee. Net plus fee must equal the gross collection. For a payout covering multiple payments, each payment needs its identifiable statement line. The match is recorded in TaslimAI. Review and submit the journal in ERPNext, where general ledger postings and financial statements are maintained. The payout match alone does not post bank movement or fees.

### Match a Wayl statement to a bank entry

Open **Finance → Wayl settlements**. Each batch supports up to 100 source lines and one bank entry. View access allows inspection. Reconciliation access allows recording a statement, matching bank evidence and voiding an incorrect entry.

1. In Finance, match each verified collection to its individual Wayl statement line. Record the line reference, payout date, net and fee. Choose the same payout date when assembling the statement. A refund can appear on a later statement than its original collection.
2. Enter the settlement statement reference, payout date and the net movement printed on the statement. Select the matched collections and verified refunds that the statement identifies. Finance displays **gross collections − collection fees − verified refunds** alongside the reported net. Refunds have their own provider references. Only a signed event confirmed by an authenticated Wayl refund readback supplies refund evidence. The verification time records when TaslimAI observed the refund.
3. When the bank entry arrives, record its reference, date and signed net movement. Use whole IQD for each amount. A deposit is positive, a debit is negative and a zero-net statement is supported. For example, 150,000 IQD collected less 3,000 IQD in fees and 20,000 IQD in refunds gives 127,000 IQD. If the statement reports 127,000 IQD and the bank records 126,500 IQD, the bank difference is −500 IQD. An entry remains in review when either comparison differs.
4. Finance records the operator and date for each action. A collection, refund or bank reference can belong to only one active batch. To correct a saved entry, void it with a reason and supporting reference, then enter the replacement. The original batch and its evidence remain visible.

This register records statement and bank evidence in TaslimAI. Recording a match does not initiate a refund, move money, create an ERPNext journal, or enable public checkout. The register can be empty until eligible records arrive. Older refunds without a verified Finance receipt require separate review.

### Configure the draft connector

Use a dedicated ERPNext integration user on `taslimai.frappe.cloud`. Grant read access to the TaslimAI Company and the two mapped Account records, alongside read and create access to Journal Entry. Use an account scoped to the intended company and keep document submission with accounting staff. This adapter targets Frappe v16's document API.

| API service setting | Value to supply |
| --- | --- |
| `Finance__ErpNext__Enabled` | Defaults to false. Enable after confirming the integration account and ledgers. |
| `Finance__ErpNext__SiteUrl` | `https://taslimai.frappe.cloud` |
| `Finance__ErpNext__Company` | Exact name of the TaslimAI Company with USD as its default currency |
| `Finance__ErpNext__ClearingAccount` | Exact name of the active USD posting ledger for Wayl clearing under Assets |
| `Finance__ErpNext__CustomerCreditsAccount` | Exact name of the active USD posting ledger for customer advances under Liabilities |
| `Finance__ErpNext__ApiKey`, `Finance__ErpNext__ApiSecret` | Integration user's credentials, held in the API service's secret settings |

The collection workflow can be rehearsed with the real TaslimAI API, a disposable database and local Wayl and Frappe test doubles:

```sh
dotnet test apps/api.Tests/Taslim.Api.Tests.csproj --filter FullyQualifiedName~FinancePaymentWorkflowIntegrationTests
```

The test checks a pending settlement, a verified payment, a replay, recovery after ERPNext saves a draft and loses its response, and a payout with a processing fee.

### Reconcile provider bills

The account selector uses the billing-account identity captured when a provider attempt starts. Configure new accounts through the API setting `ProviderSpendReceipts__AccountScopes__<provider>`, using a stable non-secret identifier for the supplier billing account. Keep using the same identifier while the supplier account is unchanged. Taslim stores a provider-specific digest. Historical attempts that omitted the account key remain unallocated. Each comparison covers one account and one service period. Consolidated invoices spanning several Taslim provider keys require supplier-supported allocation before a comparison is meaningful.

1. Open **Finance → Provider bills**. Select the provider and its billing account, then enter the supplier invoice number, invoice date, inclusive UTC service dates, USD usage charges and any credit on that invoice. Enter tax and other charges separately. The resulting total should agree with the supplier's amount payable, while the usage comparison uses only the service usage charges. Keep the supporting invoice reference with the entry. This register covers USD service invoices. Track top-ups separately in provider wallet statements.
2. Compare the billed usage before credits to verified USD receipts for the selected provider account. If the supplier itemizes charges by UTC day and model, enter those lines to compare each group. Any remaining invoice amount has no day or model attribution. The evidence detail identifies the job, model, feature, workspace and user when recorded. The matching period uses the generation attempt's UTC start date. The supplier may use a different billing cutoff. Costs with missing account attribution, estimates, and reported costs awaiting provider evidence remain visible separately. A period with no verified receipts has an unknown difference.
3. Review the difference, refresh if late receipts have arrived, and record the explanation and supporting reference. For example, USD 1,020 invoiced against USD 980 of verified usage leaves USD 40 to explain. Reviewing that exception preserves both amounts. Void and replace an incorrect unlinked bill to preserve its history.
4. To check the accounting balance, configure the exact ERPNext supplier name for each provider in the API service's `Finance:ErpNext:ProviderBillSuppliers` dictionary. Grant the integration user read access to the TaslimAI Company and its Purchase Invoice records. An operator with Finance reconciliation permission can enter the submitted Purchase Invoice's document ID. Taslim compares the company, supplier, invoice number, USD denomination, total and supplier invoice date when recorded in ERPNext. It saves a link, the outstanding balance, and the time checked. Refresh the link after accounting applies a payment or credit. A zero balance can result from either.
5. For a prepaid provider account, enter its statement opening balance, cash top-ups, credits, usage, other debits and reported closing balance. The statement difference is reported closing less calculated closing, where calculated closing equals opening plus cash top-ups and credits less usage and other debits. Keep the statement and the evidence for cash funding. These entries support reconciliation and do not create a purchase or a payment in ERPNext.

Finance grants apply to provider invoices and wallet statements. View access allows inspection. Reconcile access allows entry and review. The ERPNext supplier invoice check only reads the existing accounting document. Purchase approvals, payment execution and ledger posting stay in ERPNext.
