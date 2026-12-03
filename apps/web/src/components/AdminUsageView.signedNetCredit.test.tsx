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
      "admin.backAccount": "Back to account",
      "admin.eyebrow": "Operations",
      "admin.usageTitle": "Usage and costs",
      "admin.usageSubtitle": "Internal provider accounting.",
      "admin.transactions": "Transactions",
      "admin.providerCost": "Provider cost",
      "admin.customerCharges": "Net customer charges",
      "admin.overReversedTransactions": "Over-reversed transactions",
      "admin.excessReversedAmount": "Over-reversal credit",
      "admin.overReversed": "Over-reversed",
      "admin.anomaly": "Anomaly",
      "admin.today": "Today",
      "admin.sevenDays": "7 days",
      "admin.thirtyDays": "30 days",
      "admin.from": "From",
      "admin.to": "To",
      "admin.apply": "Apply",
      "admin.loading": "Loading report...",
      "admin.timestamp": "Timestamp",
      "admin.feature": "Feature",
      "admin.workspace": "Workspace",
      "admin.status": "Status",
      "admin.recent": "Recent transactions",
      "admin.inspect": "Inspect",
      "admin.empty": "No transactions.",
      "admin.transaction": "Transaction",
      "admin.provider": "Provider",
      "admin.model": "Model",
      "admin.providerCostExact": "Provider cost",
      "admin.estimatedCost": "Estimated cost",
      "admin.grossCharge": "Gross charge",
      "admin.reversedAmount": "Reversed amount",
      "admin.netCharge": "Net charge",
      "admin.currency": "Currency",
      "admin.costBasis": "Cost basis",
      "admin.user": "User",
      "admin.generationJob": "Generation job",
      "admin.inputTokens": "Input tokens",
      "admin.outputTokens": "Output tokens",
      "admin.imageInputTokens": "Image input tokens",
      "admin.imageOutputTokens": "Image output tokens",
      "admin.latency": "Latency",
      "admin.pricingVersion": "Pricing version",
      "admin.failureCode": "Failure code",
      "admin.noValue": "—",
      "admin.unknown": "Unknown",
      "admin.actual": "Actual",
      "admin.estimated": "Estimated",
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

const transaction: AdminUsageTransaction = {
  id: "usage-1",
  createdAt: "2026-11-30T12:00:00Z",
  completedAt: null,
  workspaceId: "workspace-1",
  workspaceName: "Customer workspace",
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
  inputTokens: null,
  cachedInputTokens: null,
  outputTokens: null,
  imageInputTokens: null,
  imageOutputTokens: null,
  latencyMs: null,
  estimatedProviderCostUsd: null,
  providerCostUsd: 0,
  chargedAmount: -1,
  grossChargedAmount: 1,
  reversedAmount: 2,
  isOverReversed: true,
  excessReversedAmount: 1,
  currency: "USD",
  costBasis: null,
  pricingVersion: null,
  pricingSnapshotJson: null,
  safeMetadataJson: null,
  failureCode: null,
  isAnomalous: false,
  anomalyCode: null,
  refundedAt: "2026-11-30T12:00:00Z",
};
const report: AdminUsageReport = {
  summary: {
    fromUtc: "2026-11-30T00:00:00Z",
    toUtc: "2026-12-01T00:00:00Z",
    transactionCount: 1,
    successfulCount: 0,
    failedCount: 0,
    cancelledCount: 0,
    refundedCount: 1,
    totalProviderCostUsd: 0,
    totalCustomerChargesUsd: -1,
    pendingEstimatedProviderCostUsd: 0,
    anomalousCount: 0,
    overReversedTransactionCount: 1,
    excessReversedAmountUsd: 1,
    currency: "USD",
  },
  breakdowns: {
    byFeature: [{ feature: "Image", transactionCount: 1, successfulCount: 0, failedCount: 0, cancelledCount: 0, providerCostUsd: 0, customerChargesUsd: -1 }],
    byDay: [{ dayUtc: "2026-11-30T00:00:00Z", transactionCount: 1, providerCostUsd: 0, customerChargesUsd: -1 }],
    byWorkspace: [{ workspaceId: "workspace-1", workspaceName: "Customer workspace", transactionCount: 1, providerCostUsd: 0, customerChargesUsd: -1 }],
    byUser: [{ userId: "user-1", email: "customer@example.test", displayName: "Customer", transactionCount: 1, providerCostUsd: 0, customerChargesUsd: -1 }],
    byStatus: [{ status: "Refunded", transactionCount: 1, successfulCount: 0, failedCount: 0, cancelledCount: 0, providerCostUsd: 0, customerChargesUsd: -1 }],
  },
  transactions: { items: [transaction], page: 1, pageSize: 20, totalCount: 1, totalPages: 1 },
};

let root: Root;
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

describe("AdminUsageView signed net credit display", () => {
  it("shows signed net and labels the excess as credit in summary and transaction detail", async () => {
    await act(async () => {
      root = createRoot(container);
      root.render(<AdminUsageView />);
      await new Promise((resolve) => window.setTimeout(resolve, 0));
    });

    expect(container.textContent).toContain("Net customer charges");
    expect(container.textContent).toContain("-1.00000000 USD");
    expect(container.textContent).toContain("Over-reversal credit: 1.00000000 USD");

    const inspect = [...container.querySelectorAll("button")].find((button) => button.textContent?.includes("Inspect"));
    expect(inspect).toBeDefined();
    await act(async () => {
      inspect?.click();
      await new Promise((resolve) => window.setTimeout(resolve, 0));
    });
    expect(harness.api.getAdminUsageTransaction).toHaveBeenCalledWith("usage-1");
    expect(container.textContent).toContain("Net charge");
    expect(container.textContent).toContain("Gross charge");
    expect(container.textContent).toContain("Over-reversal credit: 1.00000000 USD");
  });
});
