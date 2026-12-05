// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { financeApi } from "@/lib/adminFinanceApi";
import { ownerFinancialReportsApi, type ProfitAndLossReport, type ReportPeriod } from "@/lib/ownerFinancialReportsApi";
import { OwnerFinancialReportsView } from "./OwnerFinancialReportsView";

vi.mock("./AuthProvider", () => ({ useAuth: () => ({ user: { id: "owner" } }) }));
vi.mock("./LocaleProvider", async () => {
  const { translate } = await import("@/lib/i18n");
  return { useLocale: () => ({ t: (key: string) => translate("en", key), languagePackId: "en" }) };
});
vi.mock("@/lib/adminFinanceApi", () => ({ financeApi: { capabilities: vi.fn() } }));
vi.mock("@/lib/ownerFinancialReportsApi", () => ({ ownerFinancialReportsApi: { profitAndLoss: vi.fn() } }));

const statementUrl = "https://taslimai.frappe.cloud/desk/query-report/Profit%20and%20Loss%20Statement";
const ownerRights = { canView: true, canManageAccess: true, canReconcile: true, canCreateDrafts: true };
function report({ from, to }: ReportPeriod): ProfitAndLossReport {
  return { from, to, checkedAt: "2026-05-18T08:00:00Z", snapshotAt: "2026-05-17 23:12:01", company: "TaslimAI",
    currency: "USD", reportUrl: statementUrl + "?company=TaslimAI", hasActivity: true,
    incomeUsd: "9007199254740993.01", expenseUsd: "9007199254740994.26", netProfitUsd: "-1.25",
    months: [{ month: from.slice(0, 7), incomeUsd: "9007199254740993.01", expenseUsd: "9007199254740994.26", netProfitUsd: "-1.25" }] };
}
const fetchReport = vi.mocked(ownerFinancialReportsApi.profitAndLoss);
let container: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.resetAllMocks(); vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.useFakeTimers({ toFake: ["Date"] }); vi.setSystemTime(new Date("2026-05-18T11:00:00Z"));
  vi.mocked(financeApi.capabilities).mockResolvedValue(ownerRights);
  fetchReport.mockImplementation(async period => report(period));
  container = document.createElement("div"); document.body.append(container); root = createRoot(container);
});
afterEach(async () => {
  await act(async () => root.unmount());
  container.remove(); vi.useRealTimers(); vi.unstubAllGlobals();
});
const render = () => act(async () => root.render(<OwnerFinancialReportsView />));
function button(text: string) {
  const element = [...container.querySelectorAll("button")].find(b => b.textContent === text);
  if (!element) throw Error("Missing " + text);
  return element;
}
const click = (text: string) => act(async () => button(text).click());
async function date(name: string, value: string) {
  const input = container.querySelector<HTMLInputElement>(`input[name="${name}"]`)!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, value);
    input.dispatchEvent(new Event("change", { bubbles: true }));
  });
}
describe("Owner profit and loss", () => {
  it("keeps ERP report data and links out of delegated Finance views", async () => {
    vi.mocked(financeApi.capabilities).mockResolvedValue({ ...ownerRights, canManageAccess: false });
    await render();
    expect(fetchReport).not.toHaveBeenCalled(); expect(container.querySelector("form")).toBeNull();
    expect(container.querySelector('a[href*="frappe.cloud"]')).toBeNull();
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("Only the TaslimAI owner");
  });
  it("reads UTC month to date and preserves negative and large exact USD amounts", async () => {
    await render();
    expect(fetchReport).toHaveBeenCalledWith({ from: "2026-05-01", to: "2026-05-18" }, expect.any(AbortSignal));
    expect(container.querySelector("tbody")?.textContent).toContain("May 2026");
    expect(container.querySelector("tbody")?.textContent).toContain("9,007,199,254,740,993.01");
    expect(container.querySelector(".owner-report-net-loss")).not.toBeNull();
    expect(container.textContent).toContain("-USD"); expect(container.textContent).toContain("1.25");
    expect(container.textContent).toContain("2026-05-17 23:12:01");
    expect(container.querySelector('a[href*="frappe.cloud"]')?.getAttribute("href")).toBe(statementUrl + "?company=TaslimAI");
  });
  it.each([["1.25", "profit"], ["0.00", "flat"]])("uses a distinct display for a reported net of %s", async (value, tone) => {
    fetchReport.mockImplementation(async period => ({ ...report(period), netProfitUsd: value }));
    await render();
    expect(container.querySelector(`.owner-report-net-${tone}`)?.textContent).toContain("Net profit / loss");
  });
  it("keeps drafts and the period shown distinct, rejects long or reversed ranges, and permits a single day", async () => {
    await render(); await date("from", "2025-01-01");
    expect(container.querySelector(".owner-report-result-heading h2")?.textContent).toContain("May");
    await click("Run report");
    expect(fetchReport).toHaveBeenCalledTimes(1);
    expect(container.querySelector('[role="alert"]')).not.toBeNull();
    await date("from", "2026-05-17"); await date("to", "2026-05-16"); await click("Run report");
    expect(fetchReport).toHaveBeenCalledTimes(1);
    await date("to", "2026-05-17"); await click("Run report");
    expect(fetchReport).toHaveBeenLastCalledWith({ from: "2026-05-17", to: "2026-05-17" }, expect.any(AbortSignal));
    expect(container.querySelector('[role="alert"]')).toBeNull();
  });
  it("ignores an older response after switching periods and distinguishes an empty source from zero profit", async () => {
    let finish!: (value: ProfitAndLossReport) => void;
    fetchReport.mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
      .mockImplementationOnce(async period => ({ ...report(period), hasActivity: false, incomeUsd: null, expenseUsd: null,
        netProfitUsd: null, months: [] }));
    await render(); await click("Last month");
    expect(fetchReport.mock.calls[0][1].aborted).toBe(true);
    await act(async () => finish(report({ from: "2026-05-01", to: "2026-05-18" })));
    expect(container.textContent).toContain("No balances to display"); expect(container.textContent).toContain("Apr");
    expect(container.querySelector("table")).toBeNull(); expect(container.querySelector(".owner-report-metrics")).toBeNull();
  });
  it.each([
    ["erpnext_disabled", "Connect the TaslimAI books"],
    ["erpnext_configuration", "Check the ERPNext configuration"],
    ["erpnext_report_permission", "ERPNext report access required"],
    ["erpnext_report_invalid", "Report could not be verified"],
    ["erpnext_unavailable", "Report unavailable"],
  ])("explains %s, keeps the native period on retry, and omits financial values", async (code, heading) => {
    fetchReport.mockRejectedValueOnce(new ApiError(503, "private ERP detail", undefined, code));
    await render();
    expect(container.querySelector('[role="alert"] h2')?.textContent).toBe(heading);
    expect(container.textContent).not.toContain("private ERP detail");
    expect(container.querySelector(".owner-report-metrics")).toBeNull();
    const source = new URL(container.querySelector<HTMLAnchorElement>('a[href*="frappe.cloud"]')!.href);
    expect(source.searchParams.get("period_start_date")).toBe("2026-05-01");
    expect(source.searchParams.get("period_end_date")).toBe("2026-05-18"); expect(source.searchParams.has("company")).toBe(false);
    expect(source.searchParams.get("presentation_currency")).toBe("USD");
    expect(source.searchParams.get("periodicity")).toBe("Monthly");
    await click("Try again"); expect(container.querySelector("table")).not.toBeNull();
  });
  it("removes loaded figures and the native link if the owner's access is revoked", async () => {
    await render(); fetchReport.mockRejectedValueOnce(new ApiError(403, "forbidden"));
    await click("Run report");
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("Only the TaslimAI owner");
    expect(container.querySelector("table")).toBeNull(); expect(container.querySelector(".owner-report-metrics")).toBeNull();
    expect(container.querySelector('a[href*="frappe.cloud"]')).toBeNull();
  });
});
