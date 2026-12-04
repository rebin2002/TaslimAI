// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { request } from "@/lib/api";
import { ProviderBillWallet } from "./ProviderBillWallet";

vi.mock("@/lib/api", async importActual => ({ ...await importActual<typeof import("@/lib/api")>(), request: vi.fn() }));
vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ languagePackId: "en" }) }));
const scope = { provider: "openai", accountKey: "openai:ABC123" };
const statement = { ...scope, id: "record-one", revision: 2, statementReference: "January wallet", evidenceReference: "January PDF",
  topUpEvidenceReference: "Bank line 10", periodStart: "2025-01-01", periodEnd: "2025-01-31",
  openingUsd: 100, cashTopUpsUsd: 50, creditsUsd: 5, usageUsd: 80, otherDebitsUsd: 2, closingUsd: 70 };
const data = { statements: [{ statement, expectedClosingUsd: 73, varianceUsd: -3, openingDifferenceUsd: null }], hasMore: false };
let root: Root, container: HTMLElement;
beforeEach(() => {
  vi.resetAllMocks(); vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div"); document.body.append(container); root = createRoot(container);
  vi.mocked(request).mockResolvedValue(data);
});
afterEach(async () => { await act(async () => root.unmount()); container.remove(); vi.unstubAllGlobals(); });
async function render(canReconcile: boolean) {
  await act(async () => root.render(<ProviderBillWallet scopes={[scope]} canReconcile={canReconcile} />));
}
function button(label: string) {
  return [...container.querySelectorAll("button")].find(element => element.textContent === label);
}
describe("Prepaid statement workflow", () => {
  it("exposes the statement difference and evidence to viewers while limiting mutations", async () => {
    await render(false);
    expect(container.querySelector("summary")?.textContent).toContain("Review difference");
    expect(container.textContent).toContain("-$3.00");
    expect(container.textContent).toContain("Bank line 10");
    expect(button("Correct statement")).toBeUndefined();
    expect(button("Record statement")).toBeUndefined();
  });
  it("sends a correction with the displayed revision, evidence and original scope", async () => {
    await render(true);
    await act(async () => button("Correct statement")!.click());
    const amount = container.querySelector<HTMLInputElement>('[name="closingUsd"]')!;
    const reason = container.querySelector<HTMLInputElement>('[name="correctionReason"]')!;
    amount.value = "73"; reason.value = "Corrected supplier PDF";
    await act(async () => container.querySelector("form")!.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true })));
    const update = vi.mocked(request).mock.calls.find(call => call[1]?.method === "PUT");
    expect(update?.[0]).toBe("/api/admin/finance/provider-wallet-statements/record-one");
    expect(update?.[2]).toBe(true);
    expect(JSON.parse(String(update?.[1]?.body))).toMatchObject({ ...scope, closingUsd: 73, expectedRevision: 2, correctionReason: "Corrected supplier PDF", topUpEvidenceReference: "Bank line 10" });
  });
});
