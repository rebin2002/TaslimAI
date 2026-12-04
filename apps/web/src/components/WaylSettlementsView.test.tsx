// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { financeApi } from "@/lib/adminFinanceApi";
import { settlementApi, settlementInput, type SettlementDetail, type SettlementLine } from "@/lib/waylSettlementApi";
import { WaylSettlementsView } from "./WaylSettlementsView";

vi.mock("./AuthProvider", () => ({ useAuth: () => ({ user: { id: "staff", isAdmin: false } }) }));
vi.mock("./LocaleProvider", async () => {
  const { translate } = await import("@/lib/i18n");
  return { useLocale: () => ({ t: (key: string, args?: Record<string,string>) => translate("en", key, args), languagePackId: "en" }) };
});
vi.mock("@/lib/adminFinanceApi", () => ({ financeApi: { capabilities: vi.fn() } }));
vi.mock("@/lib/waylSettlementApi", async real => ({ ...await real<typeof import("@/lib/waylSettlementApi")>(),
  settlementApi: { list: vi.fn(), detail: vi.fn(), candidates: vi.fn(), create: vi.fn(), bank: vi.fn(), void: vi.fn() } }));

const payoutDate = "2025-05-16";
const large = "9007199254740993";
const receipt: SettlementLine = { kind: "collection", sourceId: "c1", paymentId: "p1", sourceReference: "COL-17",
  paymentReference: "WAYL-1", date: payoutDate, amountIqd: "10000", feeIqd: "250" };
const refund: SettlementLine = { kind: "refund", sourceId: "r1", paymentId: "p2", sourceReference: "REF-21",
  paymentReference: "WAYL-2", date: payoutDate, amountIqd: large, feeIqd: "0" };
const entry: SettlementDetail = { batch: { id: "batch", revision: "v1", statementReference: "ST-55", payoutDate, status: "awaitingBank",
  grossIqd: "10000", feeIqd: "250", refundIqd: "0", statementNetIqd: "9750", expectedNetIqd: "9750", statementDifferenceIqd: "0",
  bankReference: null, bankDate: null, bankNetIqd: null, bankDifferenceIqd: null, createdAt: "2025-05-16T11:00:00Z", createdBy: "finance-user",
  bankMatchedAt: null, bankMatchedBy: null, voidedAt: null, voidedBy: null, voidReason: null, voidEvidence: null }, lines: [receipt] };
let container: HTMLDivElement, root: Root;
beforeEach(() => {
  vi.resetAllMocks(); vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div"); document.body.append(container); root = createRoot(container);
  vi.mocked(settlementApi.list).mockResolvedValue({ items: [entry.batch], totalCount: 1 });
  vi.mocked(settlementApi.detail).mockResolvedValue(entry);
});
afterEach(async () => { await act(async () => root.unmount()); container.remove(); vi.unstubAllGlobals(); });

async function render(canView: boolean, canReconcile = false) {
  vi.mocked(financeApi.capabilities).mockResolvedValue({ canView, canReconcile, canCreateDrafts: false, canManageAccess: false });
  await act(async () => root.render(<WaylSettlementsView />));
}
const findButton = (name: string) => [...container.querySelectorAll("button")].find(b => b.textContent?.trim() === name);
async function click(name: string) {
  const b = findButton(name); expect(b, name).toBeDefined(); await act(async () => b!.click());
}
async function input(name: string, value: string) {
  const el = container.querySelector<HTMLInputElement>(`input[name="${name}"]`)!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(el, value);
    el.dispatchEvent(new Event("input", { bubbles: true })); el.dispatchEvent(new Event("change", { bubbles: true }));
  });
}
async function submit() {
  await act(async () => { container.querySelector("form")!.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true })); });
}
describe("Wayl settlement workspace", () => {
  it("withholds private records when a signed-in account lacks Finance", async () => {
    await render(false);
    expect(container.querySelector('[role="alert"]')).not.toBeNull();
    expect(settlementApi.list).not.toHaveBeenCalled();
    expect(settlementApi.candidates).not.toHaveBeenCalled();
    expect(container.textContent).not.toContain("ST-55");
  });
  it("lets delegated viewers inspect sums and source evidence without mutation or candidate controls", async () => {
    await render(true); await click("ST-55");
    expect(container.textContent).toContain("COL-17");
    expect(container.textContent).toContain("9,750"); expect(container.textContent).toContain("Bank entry pending");
    expect(findButton("Record statement")).toBeUndefined(); expect(findButton("Record bank entry")).toBeUndefined();
    expect(findButton("Void statement")).toBeUndefined(); expect(settlementApi.candidates).not.toHaveBeenCalled();
  });
  it("retains selected sources across kinds and reuses the exact request ID when the first response is lost", async () => {
    vi.mocked(settlementApi.candidates).mockImplementation(async kind => ({ items: [kind === "refund" ? refund : receipt], totalCount: 1 }));
    vi.mocked(settlementApi.create).mockRejectedValueOnce(new Error("response lost")).mockResolvedValueOnce(entry);
    await render(true, true); await click("Record statement"); await input("statementReference", "ST-55");
    await input("payoutDate", payoutDate); await input("statementNetIqd", "-9007199254731243");
    await act(async () => container.querySelector<HTMLInputElement>('[type="checkbox"]')!.click());
    await click("Refunds"); await act(async () => container.querySelector<HTMLInputElement>('[type="checkbox"]')!.click());
    expect(container.querySelector<HTMLInputElement>('[name="payoutDate"]')?.disabled).toBe(true);
    const facts = container.querySelector(".settlement-facts")!.textContent;
    expect(facts).toContain("9,007,199,254,740,993"); expect(facts).toContain("9,007,199,254,731,243");
    await submit(); expect(container.querySelector('[role="alert"]')).not.toBeNull();
    await submit();
    const [first, replay] = vi.mocked(settlementApi.create).mock.calls;
    expect(first[0]).toEqual({ statementReference:"ST-55", payoutDate, statementNetIqd:"-9007199254731243",
      collectionIds:["c1"], refundIds:["r1"], requestId:expect.stringMatching(/^[0-9a-f-]{36}$/i) });
    expect(replay[0]).toEqual(first[0]); expect(container.textContent).toContain("ST-55");
  });
  it("sends bank evidence with the reviewed revision and hides loaded finance data when access is revoked", async () => {
    vi.mocked(settlementApi.bank).mockRejectedValue(new ApiError(403, "revoked"));
    await render(true, true); await click("ST-55"); await click("Record bank entry");
    await input("bankReference","BANK-9"); await input("bankDate",payoutDate); await input("bankNetIqd","−٩٧٥٠"); await submit();
    expect(settlementApi.bank).toHaveBeenCalledWith("batch",{ revision:"v1", bankReference:"BANK-9", bankDate:payoutDate, bankNetIqd:"-9750" });
    expect(container.textContent).not.toContain("ST-55"); expect(container.textContent).not.toContain("COL-17");
    expect(container.querySelector('[role="alert"]')).not.toBeNull();
  });
  it("retains the bank entry and correction evidence in the voided history", async () => {
    const finished = { ...entry.batch, status: "reconciled" as const, bankReference: "BANK-9", bankDate: payoutDate,
      bankNetIqd: "9750", bankDifferenceIqd: "0", bankMatchedAt: "2025-05-16T12:00:00Z", bankMatchedBy: "bank-user" };
    vi.mocked(settlementApi.detail).mockResolvedValue({ batch: finished, lines: [receipt] });
    vi.mocked(settlementApi.void).mockResolvedValue({ batch: { ...finished, revision: "v2", status: "void",
      voidedAt:"2025-05-17T12:00:00Z", voidedBy:"reviewer", voidReason:"Duplicate statement", voidEvidence:"Wayl correction 55" }, lines:[receipt] });
    await render(true, true); await click("ST-55"); await click("Void statement");
    await input("reason", "Duplicate statement"); await input("evidenceReference", "Wayl correction 55"); await submit();
    expect(settlementApi.void).toHaveBeenCalledWith("batch", { revision:"v1", reason:"Duplicate statement", evidenceReference:"Wayl correction 55" });
    expect(container.textContent).toContain("Voided"); expect(container.textContent).toContain("Wayl correction 55");
    expect(container.textContent).toContain("BANK-9"); expect(findButton("Void statement")).toBeUndefined();
  });
});
it("validates whole IQD and preserves exact precision for signed numbers in localized input", () => {
  expect(settlementInput("۹۰۰۷۱۹۹۲۵۴۷۴۰۹۹۳")).toBe(large);
  expect(settlementInput("-0")).toBe("0");
  for (const invalid of ["", "1e4", "12.5", "9,900", "1234567890123456789"]) expect(settlementInput(invalid)).toBeNull();
});
