// @vitest-environment jsdom
import { act, type ReactNode } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { UsageHistory, UsageSummary } from "@/lib/api";
import { UsageView } from "./UsageView";

const harness = vi.hoisted(() => ({
  api: {
    getUsageSummary: vi.fn(),
    getUsageHistory: vi.fn(),
  },
}));

vi.mock("@/components/AuthProvider", () => ({
  useAuth: () => ({ workspace: { id: "workspace-1" } }),
}));
vi.mock("@/components/LocaleProvider", () => ({
  useLocale: () => ({
    locale: "en",
    t: (key: string) => ({
      "navigation.account": "Account",
      "usage.eyebrow": "Usage accounting",
      "usage.title": "Usage",
      "usage.subtitle": "Usage accounting for this workspace.",
      "usage.internalNotice": "Customer charges are not active.",
      "usage.loading": "Loading usage...",
      "usage.totalRequests": "Total requests",
      "usage.completedRequests": "Completed",
      "usage.failedRequests": "Failed",
      "usage.customerCharge": "Net customer charge",
      "usage.customerChargeNote": "Net after reversals",
      "usage.reversalCredit": "Over-reversal credit",
      "usage.usd": "USD",
      "usage.tokens": "Token usage",
      "usage.inputTokens": "Input tokens",
      "usage.cachedInputTokens": "Cached input tokens",
      "usage.outputTokens": "Output tokens",
      "usage.history": "Usage history",
      "usage.noUsage": "No usage recorded.",
      "usage.featureImage": "Image generations",
      "usage.featureOther": "Other activity",
      "usage.featureChat": "Chat",
      "usage.refunded": "Refunded",
    } as Record<string, string>)[key] ?? key,
  }),
}));
vi.mock("@/lib/api", () => ({ api: harness.api }));
vi.mock("next/link", () => ({
  default: ({ href, children }: { href: string; children?: ReactNode }) => <a href={href}>{children}</a>,
}));
vi.mock("lucide-react", () => {
  const Icon = () => null;
  return { ArrowLeft: Icon, BarChart3: Icon, CheckCircle2: Icon, CircleAlert: Icon, Coins: Icon, Hash: Icon, ReceiptText: Icon };
});

const summary: UsageSummary = {
  totalRequests: 1,
  completedRequests: 0,
  failedRequests: 0,
  cancelledRequests: 0,
  refundedRequests: 1,
  inputTokens: 0,
  cachedInputTokens: 0,
  outputTokens: 0,
  customerChargedAmount: -1,
  reversalCreditAmount: 1,
  chargedUnit: "Usd",
};
const history: UsageHistory = {
  items: [{
    id: "usage-1",
    feature: "Image",
    status: "Refunded",
    inputTokens: null,
    cachedInputTokens: null,
    outputTokens: null,
    chargedAmount: -1,
    reversalCreditAmount: 1,
    chargedUnit: "Usd",
    createdAt: "2026-12-01T12:00:00Z",
    completedAt: null,
    failureCode: null,
  }],
  page: 1,
  pageSize: 20,
  totalCount: 1,
  totalPages: 1,
};

let root: Root;
let container: HTMLDivElement;

beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  harness.api.getUsageSummary.mockReset().mockResolvedValue(summary);
  harness.api.getUsageHistory.mockReset().mockResolvedValue(history);
});

afterEach(() => {
  act(() => root?.unmount());
  container.remove();
  vi.unstubAllGlobals();
});

describe("UsageView signed net credit display", () => {
  it("shows a negative customer net and labels excess reversal separately as credit", async () => {
    await act(async () => {
      root = createRoot(container);
      root.render(<UsageView />);
      await new Promise((resolve) => window.setTimeout(resolve, 0));
    });

    expect(harness.api.getUsageSummary).toHaveBeenCalledWith("workspace-1");
    expect(harness.api.getUsageHistory).toHaveBeenCalledWith("workspace-1", 1);
    expect(container.textContent).toContain("Net customer charge");
    expect(container.textContent).toContain("-1.00000000 USD");
    expect(container.textContent).toContain("Over-reversal credit: 1.00000000 USD");
  });

  it("preserves the API's eight decimal places in both the customer summary and history", async () => {
    harness.api.getUsageSummary.mockResolvedValue({
      ...summary,
      customerChargedAmount: -1000000000,
      customerChargedAmountExact: "-1000000000.00000001",
      reversalCreditAmount: 1000000000,
      reversalCreditAmountExact: "1000000000.00000001",
    });
    harness.api.getUsageHistory.mockResolvedValue({
      ...history,
      items: [{
        ...history.items[0],
        chargedAmount: -2000000000,
        chargedAmountExact: "-2000000000.00000003",
        reversalCreditAmount: 2000000000,
        reversalCreditAmountExact: "2000000000.00000003",
      }],
    });

    await act(async () => {
      root = createRoot(container);
      root.render(<UsageView />);
    });
    expect(container.textContent).toContain("-1000000000.00000001 USD");
    expect(container.textContent).toContain("Over-reversal credit: 1000000000.00000001 USD");
    const row = container.querySelector("tbody")?.textContent;
    expect(row).toContain("-2000000000.00000003 USD");
    expect(row).toContain("Over-reversal credit: 2000000000.00000003 USD");
  });
});
