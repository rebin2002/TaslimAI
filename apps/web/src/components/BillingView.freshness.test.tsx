/** @vitest-environment jsdom */
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { BillingView } from "./BillingView";
import type { BillingAccount } from "@/lib/api";
import type { Locale } from "@/lib/i18n";

const harness = vi.hoisted(() => ({
  auth: {
    user: { id: "user-A" },
    workspace: { id: "workspace-A" },
    loading: false,
    revalidatingSession: false,
  },
  locale: "en" as Locale,
  api: { getBillingAccount: vi.fn() },
}));

vi.mock("@/components/AuthProvider", () => ({ useAuth: () => harness.auth }));
vi.mock("@/components/LocaleProvider", () => ({
  useLocale: () => ({
    locale: harness.locale,
    t: (key: string, variables?: Record<string, string>) => Object.entries(variables ?? {})
      .reduce((text, [name, value]) => text.replaceAll(`{${name}}`, value), key),
  }),
}));
vi.mock("@/lib/api", () => ({ api: harness.api }));
vi.mock("next/link", () => ({
  default: (props: { href: string; children?: unknown }) => <a href={props.href}>{props.children as never}</a>,
}));
vi.mock("lucide-react", () => {
  const Icon = (props: Record<string, unknown>) => <span {...props} />;
  return {
    ArrowLeft: Icon, CalendarClock: Icon, CheckCircle2: Icon, Coins: Icon,
    CreditCard: Icon, History: Icon, RefreshCw: Icon, Sparkles: Icon,
  };
});

type Deferred<T> = { promise: Promise<T>; resolve: (value: T) => void; reject: (error: unknown) => void };
function deferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (error: unknown) => void;
  const promise = new Promise<T>((res, rej) => { resolve = res; reject = rej; });
  return { promise, resolve, reject };
}

function syntheticAccount(totalRemaining: number, reason: string): BillingAccount {
  const plan = { code: "synthetic", name: "Synthetic plan", monthlyPriceUsd: 0, monthlyCreditAllowance: 500, currency: "USD" };
  return {
    currentPlan: plan,
    subscription: {
      status: "Active", currentPeriodStart: "2026-11-01T00:00:00Z", currentPeriodEnd: "2026-12-01T00:00:00Z",
      nextRenewalAt: "2026-12-01T00:00:00Z", cancelAtPeriodEnd: false,
    },
    billingPeriod: { id: "synthetic-period", status: "Active", startsAt: "2026-11-01T00:00:00Z", endsAt: "2026-12-01T00:00:00Z", includedCredits: 500 },
    credits: { includedGranted: 500, includedRemaining: totalRemaining, purchasedRemaining: 0, adjustmentBalance: 0, totalRemaining },
    transactions: [{ id: `synthetic-${reason}`, type: "Grant", amount: 500, reason, createdAt: "2026-11-01T00:00:00Z" }],
    availablePlans: [{ ...plan, isCurrent: true }],
    paymentStatus: { status: "Current", provider: null, lastFailureReason: null, lastPaymentAt: null },
    actions: { checkoutAvailable: false, upgradeAvailable: false, downgradeAvailable: false, cancelAvailable: false, disabledReason: "Not available in synthetic test data." },
  };
}

let root: Root | null = null;
let container: HTMLDivElement;
let requests: Deferred<BillingAccount>[];

async function settle(run: () => void) {
  await act(async () => { run(); await Promise.resolve(); await Promise.resolve(); });
}
async function mount() {
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
  await act(async () => { root!.render(<BillingView />); await Promise.resolve(); });
}
async function rerender() {
  await act(async () => { root!.render(<BillingView />); await Promise.resolve(); });
}
function refreshButton() {
  const button = container.querySelector<HTMLButtonElement>(".billing-refresh-controls button");
  if (!button) throw new Error("billing refresh/retry button was not rendered");
  return button;
}
function freshnessStatus() {
  const status = container.querySelector<HTMLElement>(".billing-refresh-controls [role='status']");
  if (!status) throw new Error("billing freshness status was not rendered");
  return status;
}
function displayedBalance() {
  return container.querySelector(".billing-credit-card strong")?.textContent ?? null;
}

beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.useFakeTimers({ toFake: ["Date"] });
  vi.setSystemTime(new Date("2026-11-17T09:15:00Z"));
  harness.auth = { user: { id: "user-A" }, workspace: { id: "workspace-A" }, loading: false, revalidatingSession: false };
  harness.locale = "en";
  requests = [];
  harness.api.getBillingAccount.mockReset().mockImplementation(() => {
    const entry = deferred<BillingAccount>();
    requests.push(entry);
    return entry.promise;
  });
});

afterEach(() => {
  if (root) act(() => root!.unmount());
  root = null;
  container?.remove();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("BillingView freshness and request isolation", () => {
  it("keeps a historical adjustment separate from purchased and spendable credits", async () => {
    const account = syntheticAccount(90, "Historical debit");
    account.credits.purchasedRemaining = 100;
    account.credits.includedRemaining = 0;
    account.credits.historicalAdjustment = -10;
    await mount();
    await settle(() => requests[0]!.resolve(account));

    const rows = Array.from(container.querySelectorAll(".billing-definition-list dt"))
      .map(label => [label.textContent, label.nextElementSibling?.textContent]);
    expect(rows).toContainEqual(["billing.purchasedCredits", "100"]);
    expect(rows).toContainEqual(["billing.historicalAdjustment", "-10"]);
    expect(rows).toContainEqual(["billing.remainingCredits", "90"]);
    expect(displayedBalance()).toBe("90");
  });

  it("recovers from a failed read, shows the last successful time while refreshing, and ignores a late stale response", async () => {
    await mount();
    expect(harness.api.getBillingAccount).toHaveBeenCalledWith("workspace-A");
    expect(requests).toHaveLength(1);

    await settle(() => requests[0]!.reject(new Error("synthetic read failure")));
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("billing.loadError");
    expect(container.querySelector(".billing-credit-card")).toBeNull();
    expect(refreshButton().textContent).toContain("billing.retry");

    await settle(() => refreshButton().click());
    expect(requests).toHaveLength(2);
    await settle(() => requests[1]!.resolve(syntheticAccount(120, "Synthetic successful retry")));
    expect(displayedBalance()).toBe("120");
    expect(container.textContent).toContain("Synthetic successful retry");
    expect(freshnessStatus().textContent).toContain("billing.lastUpdated");

    vi.setSystemTime(new Date("2026-11-18T10:30:00Z"));
    await settle(() => refreshButton().click());
    expect(requests).toHaveLength(3);
    expect(refreshButton().disabled).toBe(true);
    expect(freshnessStatus().getAttribute("aria-busy")).toBe("true");
    expect(freshnessStatus().textContent).toContain("billing.refreshingWithLastUpdated");

    harness.auth.revalidatingSession = true;
    await rerender();
    await settle(() => document.dispatchEvent(new Event("visibilitychange")));
    expect(requests).toHaveLength(3);
    harness.auth.revalidatingSession = false;
    await rerender();
    expect(requests).toHaveLength(4);
    await settle(() => requests[3]!.resolve(syntheticAccount(234, "Synthetic fresh response")));
    expect(displayedBalance()).toBe("234");
    expect(freshnessStatus().textContent).toContain("billing.lastUpdated");
    const freshTimestamp = freshnessStatus().textContent;

    vi.setSystemTime(new Date("2026-11-19T15:45:00Z"));
    await settle(() => requests[2]!.resolve(syntheticAccount(999, "Synthetic late stale response")));
    expect(displayedBalance()).toBe("234");
    expect(container.textContent).not.toContain("Synthetic late stale response");
    expect(freshnessStatus().textContent).toBe(freshTimestamp);
  });

  it("isolates pending and completed reads across user and workspace switches", async () => {
    await mount();
    await settle(() => requests[0]!.resolve(syntheticAccount(100, "Private synthetic user A")));
    expect(displayedBalance()).toBe("100");

    await settle(() => refreshButton().click());
    expect(requests).toHaveLength(2);

    harness.auth = { ...harness.auth, user: { id: "user-B" } };
    await rerender();
    expect(requests).toHaveLength(3);
    expect(container.querySelector(".billing-credit-card")).toBeNull();
    expect(container.textContent).not.toContain("Private synthetic user A");
    expect(harness.api.getBillingAccount).toHaveBeenLastCalledWith("workspace-A");

    await settle(() => requests[2]!.resolve(syntheticAccount(200, "Private synthetic user B")));
    expect(displayedBalance()).toBe("200");
    expect(container.textContent).toContain("Private synthetic user B");
    await settle(() => requests[1]!.resolve(syntheticAccount(999, "Private synthetic late user A")));
    expect(displayedBalance()).toBe("200");
    expect(container.textContent).not.toContain("Private synthetic late user A");

    harness.auth = { ...harness.auth, workspace: { id: "workspace-B" } };
    await rerender();
    expect(requests).toHaveLength(4);
    expect(container.querySelector(".billing-credit-card")).toBeNull();
    expect(container.textContent).not.toContain("Private synthetic user B");
    expect(harness.api.getBillingAccount).toHaveBeenLastCalledWith("workspace-B");

    await settle(() => requests[3]!.resolve(syntheticAccount(400, "Private synthetic workspace B")));
    expect(displayedBalance()).toBe("400");
    expect(container.textContent).toContain("Private synthetic workspace B");
  });
});
