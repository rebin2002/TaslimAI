// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { MusicOwnerAccountingAuditResponse } from "@/lib/api";
import { MusicOwnerAccountingAudit } from "./MusicOwnerAccountingAudit";

const harness = vi.hoisted(() => ({ api: { musicOwnerAccountingAudit: vi.fn() } }));
const labels: Record<string, string> = {
  "admin.musicAuditTitle": "Music accounting visibility",
  "admin.musicAuditIntro": "Read-only owner view.",
  "admin.musicAuditRefresh": "Refresh audit",
  "admin.musicAuditLoading": "Loading owner audit…",
  "admin.musicAuditError": "The owner audit could not be loaded.",
  "admin.musicAuditEnabled": "Music generation enabled",
  "admin.musicAuditCredentials": "Provider credentials configured",
  "admin.musicAuditCharging": "Customer charging enabled",
  "admin.musicAuditEvidenceSource": "Margin evidence source configured",
  "admin.musicAuditRecordedCost": "Recorded known provider costs (USD)",
  "admin.musicAuditReservationEstimate": "Unresolved reservation estimates (USD)",
  "admin.musicAuditUnresolvedCount": "Unresolved attempts",
  "admin.musicAuditNoEstimateCount": "Unresolved attempts without a USD estimate",
  "admin.musicAuditExposure": "Recorded plus estimated exposure (USD)",
  "admin.musicAuditNonUsdAttempts": "Non-USD provider attempts",
  "admin.musicAuditNetCharges": "Internal net customer charges (USD)",
  "admin.musicAuditUnattributedLedger": "Unattributed Music ledger rows",
  "admin.musicAuditNonUsdLedger": "Non-USD attributable ledger rows",
  "admin.musicAuditMaximumUnproven": "A cumulative maximum provider cost is not proven.",
  "admin.musicAuditInvoiceUnavailable": "Verified provider-invoice evidence is unavailable.",
  "admin.musicAuditMerchantNetUnavailable": "Merchant net revenue after fees is unavailable. Internal ledger charges are not merchant revenue.",
  "admin.musicAuditAttempts": "Provider attempts",
  "admin.musicAuditReservations": "Unresolved reservations",
  "admin.musicAuditLedger": "Attributed customer ledger",
  "admin.musicAuditNone": "No rows recorded.",
  "admin.musicAuditJob": "Generation job",
  "admin.musicAuditProvider": "Provider",
  "admin.musicAuditStatus": "Status",
  "admin.musicAuditActual": "Recorded cost",
  "admin.musicAuditEstimateLabel": "Estimate",
  "admin.musicAuditEvidence": "Evidence state",
  "admin.musicAuditReferenceUnverified": "Reference (unverified)",
  "admin.musicAuditUnknown": "unknown amount",
  "admin.musicAuditGross": "Gross charge",
  "admin.musicAuditReversed": "Reversed",
  "admin.musicAuditNet": "Net ledger charge",
  "admin.musicAuditPagination": "Music audit pages",
  "admin.musicAuditPrevious": "Previous",
  "admin.musicAuditNext": "Next",
  "admin.musicAuditPage": "Page",
  "admin.musicAuditYes": "Yes",
  "admin.musicAuditNo": "No",
};

vi.mock("@/components/LocaleProvider", () => ({ useLocale: () => ({ t: (key: string) => labels[key] ?? key }) }));
vi.mock("@/lib/api", () => ({
  api: harness.api,
  ApiError: class ApiError extends Error { status = 500; },
}));

const attempt = {
  attemptId: "attempt-1",
  generationJobId: "job-1",
  attemptNumber: 1,
  provider: "synthetic-fixture",
  model: "synthetic-model",
  status: "Failed",
  jobStatus: "Failed",
  providerExecutionId: null,
  startedAt: "2026-12-03T00:00:00Z",
  completedAt: "2026-12-03T00:01:00Z",
  currency: "USD",
  estimatedProviderCost: 0.012,
  estimatedProviderCostKnown: true,
  recordedActualProviderCost: null,
  recordedActualProviderCostKnown: false,
  isUnresolvedReservation: true,
  unresolvedReservationEstimateUsd: 0.012,
  hasUnknownUsdExposure: false,
  costEvidenceStatus: "estimate_only",
  evidenceReference: "synthetic-test-receipt:ui-fixture",
  providerInvoiceEvidenceVerified: false,
};

const report: MusicOwnerAccountingAuditResponse = {
  summary: {
    currency: "USD",
    minimumMarginPercent: 30,
    musicGenerationEnabled: false,
    customerChargingEnabled: false,
    providerCredentialsConfigured: false,
    marginEvidenceSourceConfigured: false,
    providerAttemptCount: 1,
    recordedKnownProviderCostAttemptCount: 0,
    recordedKnownProviderCostUsd: 0,
    unresolvedReservationCount: 1,
    unresolvedReservationEstimateUsd: 0.012,
    unresolvedReservationWithoutUsdEstimateCount: 0,
    nonUsdProviderAttemptCount: 0,
    recordedAndEstimatedProviderExposureUsd: 0.012,
    cumulativeMaximumProviderCostProven: false,
    cumulativeMaximumProviderCostUsd: null,
    verifiedProviderInvoiceEvidenceAvailable: false,
    verifiedProviderInvoiceCostUsd: null,
    attributableUsageTransactionCount: 1,
    grossAttributableCustomerChargesUsd: 10,
    reversedAttributableCustomerChargesUsd: 2,
    netAttributableCustomerChargesUsd: 8,
    nonUsdAttributableUsageTransactionCount: 0,
    unattributedMusicLedgerTransactionCount: 0,
    merchantNetRevenueAfterFeesProven: false,
    merchantNetRevenueAfterFeesUsd: null,
  },
  attempts: { items: [attempt], page: 1, pageSize: 50, totalCount: 1, totalPages: 1 },
  unresolvedReservations: { items: [attempt], page: 1, pageSize: 50, totalCount: 1, totalPages: 1 },
  usageLedger: {
    items: [{
      transactionId: "usage-1", generationJobId: "job-1", status: "Failed", createdAt: "2026-12-03T00:01:00Z",
      currency: "USD", isBillable: true, grossCustomerCharge: 10, reversedCustomerAmount: 2,
      netCustomerCharge: 8, providerCostUsd: 0, providerCostKnown: false, costBasis: null,
    }],
    page: 1,
    pageSize: 50,
    totalCount: 1,
    totalPages: 1,
  },
};

let root: Root;
let container: HTMLDivElement;

beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  harness.api.musicOwnerAccountingAudit.mockReset().mockResolvedValue(report);
});

afterEach(() => {
  act(() => root?.unmount());
  container.remove();
  vi.unstubAllGlobals();
});

describe("MusicOwnerAccountingAudit", () => {
  it("shows distinct recorded and estimated exposure while refusing unproven finance claims", async () => {
    await act(async () => {
      root = createRoot(container);
      root.render(<MusicOwnerAccountingAudit />);
      await new Promise(resolve => window.setTimeout(resolve, 0));
    });

    expect(harness.api.musicOwnerAccountingAudit).toHaveBeenCalledWith(1, 50, expect.any(AbortSignal));
    expect(container.textContent).toContain("Recorded plus estimated exposure (USD)");
    expect(container.textContent).toContain("0.01200000 USD");
    expect(container.textContent).toContain("A cumulative maximum provider cost is not proven.");
    expect(container.textContent).toContain("Verified provider-invoice evidence is unavailable.");
    expect(container.textContent).toContain("Merchant net revenue after fees is unavailable.");
    expect(container.textContent).toContain("Reference (unverified): synthetic-test-receipt:ui-fixture");
    expect(container.textContent).not.toContain("Merchant net revenue after fees: 0.00000000 USD");
  });

  it("keeps expanded audit records through pagination and refresh, and displays sub-cent metrics", async () => {
    const paged = {
      ...report,
      summary: { ...report.summary, recordedKnownProviderCostUsd: 0.00000001 },
      attempts: { ...report.attempts, totalCount: 51, totalPages: 2 },
    };
    harness.api.musicOwnerAccountingAudit.mockResolvedValue(paged);
    await act(async () => {
      root = createRoot(container);
      root.render(<MusicOwnerAccountingAudit />);
    });
    expect(container.querySelector("dl dd")?.textContent).toBe("$0.00000001");

    const attempts = () => container.querySelector<HTMLDetailsElement>(".admin-audit-record");
    await act(async () => {
      attempts()?.querySelector("summary")?.click();
      await new Promise(resolve => window.setTimeout(resolve, 0));
    });
    expect(attempts()?.open).toBe(true);
    for (const [action, page] of [["Next", 2], ["Refresh audit", 2], ["Previous", 1]] as const) {
      const button = Array.from(container.querySelectorAll("button")).find(element => element.textContent === action);
      expect(button?.disabled).toBe(false);
      await act(async () => button?.click());
      expect(harness.api.musicOwnerAccountingAudit).toHaveBeenLastCalledWith(page, 50, expect.any(AbortSignal));
      expect(attempts()?.open).toBe(true);
    }
  });
});
