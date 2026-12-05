// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { financeApi } from "@/lib/adminFinanceApi";
import { ownerCapitalApi, type CapitalBalances, type OwnerCapitalReport } from "@/lib/ownerCapitalApi";
import type { ReportPeriod } from "@/lib/ownerFinancialReportsApi";
import { OwnerCapitalView } from "./OwnerCapitalView";

vi.mock("./AuthProvider", () => ({ useAuth: () => ({ user: { id: "owner" } }) }));
vi.mock("./LocaleProvider", async () => {
  const { translate } = await import("@/lib/i18n");
  return { useLocale: () => ({ t: (key: string) => translate("en", key), languagePackId: "en" }) };
});
vi.mock("@/lib/adminFinanceApi", () => ({ financeApi: { capabilities: vi.fn() } }));
vi.mock("@/lib/ownerCapitalApi", () => ({ ownerCapitalApi: { read: vi.fn() } }));

const rights = { canView: true, canManageAccess: true, canReconcile: true, canCreateDrafts: true };
const ledger = "https://taslimai.frappe.cloud/desk/query-report/General%20Ledger";
const empty: CapitalBalances = { hasEntries: false, openingUsd: "0.00", creditsUsd: "0.00", debitsUsd: "0.00",
  adjustmentsUsd: "0.00", netMovementUsd: "0.00", closingUsd: "0.00" };
const active = { hasEntries: true, openingUsd: "9007199254740993.01", creditsUsd: "400.02", debitsUsd: "200.14",
  adjustmentsUsd: "-2.99", netMovementUsd: "196.89", closingUsd: "9007199254741189.90" };
function capital(period: ReportPeriod, values = active): OwnerCapitalReport {
  return { ...period, ...values, currency: "USD", company: "TaslimAI", snapshotAt: null, excludedFutureOpeningEntries: 0,
    reportUrl: null, checkedAt: "2026-11-25T12:00:00Z", accounts: [{ account: "Owner equity - T", ...values }] };
}

const read = vi.mocked(ownerCapitalApi.read);
let container: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.resetAllMocks();
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.useFakeTimers({ toFake: ["Date"] });
  vi.setSystemTime(new Date("2026-11-25T12:00:00Z"));
  vi.mocked(financeApi.capabilities).mockResolvedValue(rights);
  read.mockImplementation(async period => capital(period));
  container = document.createElement("div"); document.body.append(container); root = createRoot(container);
});
afterEach(async () => {
  await act(async () => root.unmount());
  container.remove(); vi.useRealTimers(); vi.unstubAllGlobals();
});
const render = () => act(async () => root.render(<OwnerCapitalView/>));
async function click(label: string) {
  const button = [...container.querySelectorAll("button")].find(candidate => candidate.textContent === label);
  if (!button) throw new Error(label);
  await act(async () => button.click());
}
const erpLink = () => container.querySelector<HTMLAnchorElement>('a[href*="frappe.cloud"]');

describe("Owner capital", () => {
  it("displays exact booked USD balances, signed adjustments and per-account evidence", async () => {
    await render();
    expect(read).toHaveBeenCalledWith({ from: "2026-11-01", to: "2026-11-25" }, expect.any(AbortSignal));
    expect(container.textContent).not.toContain("Future-dated opening entries excluded");
    const metrics = container.querySelector(".owner-capital-totals")!;
    expect(metrics.textContent).toContain("9,007,199,254,741,189.90");
    expect(metrics.textContent).toContain("Opening and closing adjustments");
    expect(metrics.textContent).toMatch(/-USD\s*2\.99/);
    expect(container.querySelectorAll("tbody tr")).toHaveLength(1);
    expect(container.querySelector('th[scope="row"]')?.textContent).toBe("Owner equity - T");
    const target = new URL(erpLink()!.href);
    expect(target.searchParams.get("company")).toBe("TaslimAI");
    expect(JSON.parse(target.searchParams.get("account")!)).toEqual(["Owner equity - T"]);
    expect(target.searchParams.get("to_date")).toBe("2026-11-25");
  });

  it("identifies future opening entries excluded from the as-of balance", async () => {
    read.mockImplementation(async period => ({ ...capital(period), excludedFutureOpeningEntries: 3 }));
    await render();
    const label = [...container.querySelectorAll("dt")].find(dt => dt.textContent === "Future-dated opening entries excluded");
    expect(label?.nextElementSibling?.textContent).toBe("3");
  });

  it("shows source-confirmed zero balances for an unused account", async () => {
    read.mockImplementation(async period => capital(period, empty));
    await render();
    expect(container.querySelector('[role="status"]')?.textContent).toContain("no posted entries");
    expect(container.querySelector(".owner-capital-closing")?.textContent).toContain("0.00");
    expect(container.querySelector("tbody tr")).not.toBeNull();
  });

  it("distinguishes offsetting posted activity from a ledger with no entries", async () => {
    read.mockImplementation(async period => capital(period, { ...empty, hasEntries: true, creditsUsd: "30.00", debitsUsd: "30.00" }));
    await render();
    expect(container.textContent).not.toContain("no posted entries");
    expect(container.querySelector(".owner-capital-closing")?.textContent).toContain("0.00");
    expect(container.querySelector("tbody")?.textContent).toContain("30.00");
  });

  it.each([
    ["erpnext_capital_accounts", "Select the owner’s capital accounts"],
    ["erpnext_capital_history_limit", "Ledger history is too large to display here"],
    ["erpnext_disabled", "Connect the TaslimAI books"],
    ["erpnext_report_permission", "General ledger access required"],
  ])("keeps incomplete amounts out of view for %s and preserves the native ledger dates", async (code, heading) => {
    read.mockRejectedValue(new ApiError(503, "sensitive upstream detail", undefined, code));
    await render(); await click("Last month");
    expect(container.querySelector('[role="alert"] h2')?.textContent).toBe(heading);
    expect(container.textContent).not.toContain("sensitive upstream detail");
    expect(container.querySelector(".owner-capital-totals")).toBeNull();
    const target = new URL(erpLink()!.href);
    expect(target.origin + target.pathname).toBe(ledger);
    expect(target.searchParams.get("categorize_by")).toBe("");
    expect(target.searchParams.get("show_cancelled_entries")).toBe("0");
    expect(target.searchParams.get("show_amount_in_company_currency")).toBe("1");
    expect(target.searchParams.get("from_date")).toBe("2026-10-01");
    expect(target.searchParams.get("to_date")).toBe("2026-10-31");
    expect(target.searchParams.has("account")).toBe(false); expect(target.searchParams.has("company")).toBe(false);
  });

  it("rejects a mismatched range and restricts after role revocation", async () => {
    read.mockImplementationOnce(async period => capital({ ...period, from: "2000-01-01" }));
    await render();
    expect(container.textContent).toContain("Capital balances could not be verified");
    await click("Try again"); expect(container.querySelector("table")).not.toBeNull();
    read.mockRejectedValueOnce(new ApiError(403, "forbidden")); await click("Run report");
    expect(container.querySelector("table")).toBeNull(); expect(erpLink()).toBeNull();
  });

  it("does not fetch the ERP report or show a ledger link to a delegated Finance user", async () => {
    vi.mocked(financeApi.capabilities).mockResolvedValue({ ...rights, canManageAccess: false });
    await render();
    expect(read).not.toHaveBeenCalled(); expect(erpLink()).toBeNull(); expect(container.querySelector("form")).toBeNull();
  });
});
