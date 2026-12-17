// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { beforeEach, afterEach, expect, it, vi } from "vitest";
import { api, ApiError, type SignupOtpOverview } from "@/lib/api";
import { SignupOtpPanel } from "./SignupOtpPanel";

vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ languagePackId: "en" }) }));
const initial: SignupOtpOverview = { revision: "v1", enabled: true, dailyLimit: 1000, used: 400, remaining: 600, history: [] };
let host: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  host = document.createElement("div");
  document.body.appendChild(host);
  root = createRoot(host);
});
afterEach(() => {
  act(() => root.unmount());
  host.remove();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

const button = (text: string) => [...host.querySelectorAll("button")].find(b => b.textContent === text)!;
const input = () => host.querySelector("input")!;
function edit(value: string) {
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input(), value);
    input().dispatchEvent(new Event("input", { bubbles: true }));
  });
}
async function load() {
  vi.spyOn(api, "signupOtp").mockResolvedValue(initial);
  await act(async () => root.render(<SignupOtpPanel />));
  act(() => host.querySelector("summary")!.click());
}
it("keeps the setting hidden for a non-owner", async () => {
  vi.spyOn(api, "signupOtp").mockRejectedValue(new ApiError(403, "Forbidden"));
  await act(async () => root.render(<SignupOtpPanel />));
  expect(host.innerHTML).toBe("");
});
it("reviews a shared increase before saving and displays the returned remaining allowance", async () => {
  const update = vi.spyOn(api, "updateSignupOtp").mockResolvedValue({
    ...initial, dailyLimit: 1500, remaining: 1100, revision: "v2",
    history: [{ createdAt: "2026-12-17T01:00:00Z", beforeState: "1000", afterState: "1500" }],
  });
  await load();
  expect(host.textContent).toContain("400 / 1,000");
  for (const invalid of ["0", "1.5", "-12", "1e6", "", "1000", "2147483648"]) {
    edit(invalid);
    expect(button("Review change").disabled).toBe(true);
  }
  edit("١٥٠٠");
  act(() => button("Review change").click());
  expect(update).not.toHaveBeenCalled();
  expect(host.textContent).toContain("ARQAM");
  await act(async () => button("Confirm limit").click());
  expect(update).toHaveBeenCalledWith("v1", 1000, 1500);
  expect(host.textContent).toContain("1,100");
  expect(host.textContent).toContain("1,000 → 1,500");
  expect(input().value).toBe("1500");
});
it("warns before blocking new codes and requires a refresh after a conflicting edit", async () => {
  vi.spyOn(api, "updateSignupOtp").mockRejectedValue(new ApiError(409, "Conflict"));
  await load();
  edit("۲۰۰");
  act(() => button("Review change").click());
  expect(host.textContent).toContain("blocked");
  await act(async () => button("Confirm limit").click());
  expect(input().disabled).toBe(true);
  expect(host.textContent).toContain("Settings changed");
  await act(async () => button("Refresh").click());
  expect(input().value).toBe("1000");
  expect(input().disabled).toBe(false);
});
