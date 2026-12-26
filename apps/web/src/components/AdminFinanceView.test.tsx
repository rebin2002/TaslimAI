// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { financeApi, type FinanceAccess, type FinanceCapabilities, type FinancePayment } from "@/lib/adminFinanceApi";
import { AdminFinanceView } from "./AdminFinanceView";

vi.mock("./AuthProvider", () => ({ useAuth: () => ({ user: { id: "staff", isAdmin: false } }) }));
vi.mock("./LocaleProvider", async () => {
  const { translate } = await import("@/lib/i18n");
  return { useLocale: () => ({ t: (key: string, args?: Record<string, string>) => translate("en", key, args), languagePackId: "en" }) };
});
vi.mock("@/lib/adminFinanceApi", () => ({
  financeApi: { payments: vi.fn(), draft: vi.fn(), reconcile: vi.fn(), access: vi.fn(), saveAccess: vi.fn() },
}));

const viewOnly: FinanceCapabilities = { canView: true, canReconcile: false, canCreateDrafts: false, canManageAccess: false };
const payment: FinancePayment = {
  paymentId: "bba43e80-6be0-4c8a-b782-579245b57817", paymentReference: "W-203", verifiedAt: "2026-02-20T12:00:00Z",
  grossIqd: 15000, iqdPerUsd: null, rateSource: null, grossUsd: null, draftName: null, draftUrl: null, payoutReference: null,
  payoutDate: null, netIqd: null, feeIqd: null,
};
let container: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.resetAllMocks();
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
});
afterEach(async () => {
  await act(async () => root.unmount());
  container.remove();
  vi.unstubAllGlobals();
});
const render = async (capabilities: FinanceCapabilities, payments = [payment]) => {
  vi.mocked(financeApi.payments).mockResolvedValue({ capabilities, payments: { payments, totalCount: payments.length } });
  await act(async () => root.render(<AdminFinanceView />));
};
function button(text: string) {
  const result = [...container.querySelectorAll("button")].find(item => item.textContent?.trim() === text);
  if (!result) throw Error(`Missing button ${text}`);
  return result;
}
const click = async (label: string) => act(async () => button(label).click());

describe("Finance workspace", () => {
  it("lets finance-only readers inspect a payment and its linked draft without exposing write controls", async () => {
    const draftName = "TASLIM-WAYL-203";
    const draftUrl = `https://taslimai.frappe.cloud/desk/journal-entry/${draftName}`;
    await render(viewOnly, [{ ...payment, draftName, draftUrl, grossUsd: 10, iqdPerUsd: 1500, rateSource: "Wayl statement" }]);
    await click("W-203");
    expect(container.textContent).toContain("Wayl statement");
    expect(container.querySelector(`a[href="${draftUrl}"]`)?.textContent).toBe(draftName);
    expect(container.querySelector("[data-plan-simulator]")).toBeNull();
    expect(container.querySelector("form")).toBeNull();
    expect(container.querySelector('a[href="/account"]')).not.toBeNull();
    expect(container.querySelector('a[href="/account/admin/finance/reports"]')).toBeNull();
    expect(container.querySelector('a[href="/account/admin/finance/capital"]')).toBeNull();
  });

  it("shows the actual connector status and preserves the entered exchange-rate evidence for a retry", async () => {
    await render({ ...viewOnly, canCreateDrafts: true });
    await click("W-203");
    const rate = container.querySelector<HTMLInputElement>('[name="rate"]')!;
    const source = container.querySelector<HTMLInputElement>('[name="source"]')!;
    rate.value = "1500";
    source.value = "Settlement statement";
    vi.mocked(financeApi.draft).mockRejectedValueOnce(new ApiError(503, "Unavailable", undefined, "erpnext_disabled"));
    await click("Create ERPNext draft");
    expect(financeApi.draft).toHaveBeenCalledWith(payment.paymentId, { iqdPerUsd: 1500, rateSource: "Settlement statement" });
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("connection is disabled");
    expect(source.value).toBe("Settlement statement");
    vi.mocked(financeApi.draft).mockResolvedValue({ ...payment, draftName: "DRAFT-1", grossUsd: 10, iqdPerUsd: 1500, rateSource: source.value });
    await click("Create ERPNext draft");
    expect(container.textContent).toContain("ERPNext draft confirmed");
    expect(container.querySelector('[name="rate"]')).toBeNull();
  });

  it("matches a payout using the entered fee and net and displays only server-confirmed values", async () => {
    await render({ ...viewOnly, canReconcile: true });
    await click("W-203");
    const amounts = { payoutReference: "SET-4/09", payoutDate: "2026-02-23", netIqd: 14900, feeIqd: 100 };
    for (const [name, value] of Object.entries({ reference: amounts.payoutReference, date: amounts.payoutDate, net: "14900", fee: "100" })) {
      container.querySelector<HTMLInputElement>(`[name="${name}"]`)!.value = value;
    }
    vi.mocked(financeApi.reconcile).mockResolvedValue({ ...payment, ...amounts });
    await click("Match payout");
    expect(financeApi.reconcile).toHaveBeenCalledWith(payment.paymentId, amounts);
    expect(container.textContent).toContain("SET-4/09");
    expect(container.querySelector('[name="net"]')).toBeNull();
  });

  it("ties a finance-only grant update to the reviewed account and its original rights", async () => {
    await render({ ...viewOnly, canManageAccess: true }, []);
    expect(container.querySelector('a[href="/account/admin/finance/reports"]')?.textContent).toBe("Profit and loss");
    expect(container.querySelector('a[href="/account/admin/finance/capital"]')?.textContent).toBe("Owner capital");
    expect(container.querySelector("[data-plan-simulator]")).not.toBeNull();
    const account: FinanceAccess = {
      email: "finance@example.test", userId: "42", isOwner: false, isEligible: true,
      canView: true, canReconcile: false, canCreateDrafts: false,
    };
    vi.mocked(financeApi.access).mockResolvedValue(account);
    vi.mocked(financeApi.saveAccess).mockResolvedValue({ ...account, canReconcile: true });
    const field = container.querySelector<HTMLInputElement>('input[type=email]')!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(field, account.email);
      field.dispatchEvent(new Event("input", { bubbles: true }));
    });
    await click("Find account");
    const boxes = container.querySelectorAll<HTMLInputElement>('[type=checkbox]');
    await act(async () => boxes[1].click());
    await click("Save finance access");
    expect(financeApi.saveAccess).toHaveBeenCalledWith("42",
      { canView: true, canReconcile: true, canCreateDrafts: false }, { canView: true, canReconcile: false, canCreateDrafts: false });
  });
});
