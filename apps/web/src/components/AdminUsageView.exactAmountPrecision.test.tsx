// @vitest-environment jsdom
import { act, type ReactNode } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminUsageReport, AdminUsageTransaction } from "@/lib/api";
import { AdminUsageView } from "./AdminUsageView";

const harness = vi.hoisted(() => ({
  api: {
    getAdminUsageReport: vi.fn(),
    getAdminUsageTransaction: vi.fn(),
  },
}));

vi.mock("@/components/LocaleProvider", () => ({
  useLocale: () => ({
    locale: "en",
    t: (key: string) => ({
      "admin.customerCharges": "Net customer charges",
      "admin.excessReversedAmount": "Over-reversal credit",
      "admin.inspect": "Inspect",
      "admin.transaction": "Transaction",
      "admin.grossCharge": "Gross charge",
      "admin.reversedAmount": "Reversed amount",
      "admin.netCharge": "Net charge",
      "admin.noValue": "—",
    } as Record<string, string>)[key] ?? key,
  }),
}));
vi.mock("@/lib/api", () => ({ api: harness.api }));
vi.mock("next/link", () => ({
  default: ({ href, children }: { href: string; children?: ReactNode }) => <a href={href}>{children}</a>,
}));
vi.mock("lucide-react", () => {
  const Icon = () => null;
  return { ArrowLeft: Icon, BarChart3: Icon, CircleAlert: Icon, Coins: Icon, RefreshCw: Icon, Search: Icon, ShieldCheck: Icon };
});

const roundedHighMagnitude = Number("1000000000.00000001");
const transaction: AdminUsageTransaction & {
  chargedAmountExact: string;
  grossChargedAmountExact: string;
  reversedAmountExact: string;
  excessReversedAmountExact: string;
} = {
  id: "usage-high-amount",
  createdAt: "2026-12-02T12:00:00Z",
  completedAt: null,
  workspaceId: "workspace-1",
  workspaceName: "Exactness workspace",
  userId: "user-1",
  userEmail: "customer@example.test",
  userDisplayName: "Customer",
  projectId: null,
  conversationId: null,
  generationJobId: null,
  feature: "Image",
  status: "Refunded",
  provider: "mock",
  model: "test-image",
  inputTokens: 125,
  cachedInputTokens: 2,
  outputTokens: 250,
  imageInputTokens: null,
  imageOutputTokens: null,
  latencyMs: 321,
  estimatedProviderCostUsd: null,
  providerCostUsd: 0.01,
  chargedAmount: -roundedHighMagnitude,
  grossChargedAmount: 2_000_000_000,
  reversedAmount: 3_000_000_000,
  isOverReversed: true,
  excessReversedAmount: roundedHighMagnitude,
  chargedAmountExact: "-1000000000.00000001",
  grossChargedAmountExact: "2000000000.00000002",
  reversedAmountExact: "3000000000.00000003",
  excessReversedAmountExact: "1000000000.00000001",
  currency: "USD",
  costBasis: "Actual",
  pricingVersion: "pricing-v1",
  pricingSnapshotJson: null,
  safeMetadataJson: null,
  failureCode: null,
  isAnomalous: false,
  anomalyCode: null,
  refundedAt: "2026-12-02T12:00:00Z",
};

const report: AdminUsageReport & {
  summary: AdminUsageReport["summary"] & {
    totalCustomerChargesUsdExact: string;
    excessReversedAmountUsdExact: string;
  };
  transactions: AdminUsageReport["transactions"] & { items: (AdminUsageTransaction & typeof transaction)[] };
} = {
  summary: {
    fromUtc: "2026-12-01T00:00:00Z",
    toUtc: "2026-12-02T00:00:00Z",
    transactionCount: 1,
    successfulCount: 0,
    failedCount: 0,
    cancelledCount: 0,
    refundedCount: 1,
    totalProviderCostUsd: 0.01,
    totalCustomerChargesUsd: -roundedHighMagnitude,
    pendingEstimatedProviderCostUsd: 0,
    anomalousCount: 0,
    overReversedTransactionCount: 1,
    excessReversedAmountUsd: roundedHighMagnitude,
    totalCustomerChargesUsdExact: "-1000000000.00000001",
    excessReversedAmountUsdExact: "1000000000.00000001",
    currency: "USD",
  },
  breakdowns: {
    byFeature: [],
    byDay: [],
    byWorkspace: [],
    byUser: [],
    byStatus: [],
  },
  transactions: { items: [transaction], page: 1, pageSize: 20, totalCount: 1, totalPages: 1 },
};

let root: Root | undefined;
let container: HTMLDivElement;

beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  harness.api.getAdminUsageReport.mockReset().mockResolvedValue(report);
  harness.api.getAdminUsageTransaction.mockReset().mockResolvedValue(transaction);
});

afterEach(() => {
  act(() => root?.unmount());
  container.remove();
  vi.unstubAllGlobals();
});

describe("AdminUsageView exact high-magnitude amount precision", () => {
  it("renders signed net, gross, reversal, and excess credit from decimal strings", async () => {
    expect(roundedHighMagnitude).toBe(1_000_000_000);

    await act(async () => {
      root = createRoot(container);
      root.render(<AdminUsageView />);
      await new Promise((resolve) => window.setTimeout(resolve, 0));
    });

    expect(container.textContent).toContain("-1000000000.00000001 USD");
    expect(container.textContent).toContain("Over-reversal credit: 1000000000.00000001 USD");

    const inspect = [...container.querySelectorAll("button")].find((button) => button.textContent?.includes("Inspect"));
    expect(inspect).toBeDefined();
    await act(async () => {
      inspect?.click();
      await new Promise((resolve) => window.setTimeout(resolve, 0));
    });

    expect(container.textContent).toContain("2000000000.00000002 USD");
    expect(container.textContent).toContain("3000000000.00000003 USD");
    expect(container.textContent).toContain("-1000000000.00000001 USD");
    expect(container.textContent).toContain("Over-reversal credit: 1000000000.00000001 USD");
    expect(harness.api.getAdminUsageTransaction).toHaveBeenCalledWith("usage-high-amount");
  });
});
