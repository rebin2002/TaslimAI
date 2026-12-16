// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { beforeEach, afterEach, expect, it, vi } from "vitest";
import { api, ApiError, type ProviderDepartment } from "@/lib/api";
import { ProviderRoutingPanel } from "./ProviderRoutingPanel";

let host: HTMLDivElement;
let root: Root;
const chat: ProviderDepartment = {
  state: { department: "chat", revision: "v1", health: {}, todayUsd: 2, monthUsd: 33,
    rule: { mode: "Default", pinned: null, maxRequestUsd: 1, dayUsd: 10, monthUsd: 100,
      minQuality: 60, minSuccessPercent: 80, minMarginPercent: 20,
      choices: [{ key: "a/model", enabled: false, priority: 30, quality: 85, markupPercent: 30 }] } },
  candidates: [{ key: "a/model", ready: true, unit: "tokens", rate: 2, outputRate: 4 }],
};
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

async function load(mode: string) {
  vi.spyOn(api, "providerRouting").mockResolvedValue({ departments: [chat], history: [] });
  await act(async () => root.render(<ProviderRoutingPanel />));
  const select = host.querySelectorAll("select")[1];
  act(() => { select.value = mode; select.dispatchEvent(new Event("change", { bubbles: true })); });
}
const button = (text: string) => [...host.querySelectorAll("button")].find(b => b.textContent === text)!;
it("hides the panel if the owner check fails", async () => {
  vi.spyOn(api, "providerRouting").mockRejectedValue(new ApiError(403,"Forbidden"));
  await act(async () => root.render(<ProviderRoutingPanel />));
  expect(host.innerHTML).toBe("");
});
it("requires a ready manual pin and preserves unsaved edits on a conflict", async () => {
  const save = vi.spyOn(api,"updateProviderRouting").mockRejectedValue(new ApiError(409,"Stale"));
  await load("Manual");
  act(() => host.querySelector<HTMLInputElement>("input[type=checkbox]")!.click());
  expect(button("Save rule").disabled).toBe(true);
  act(() => host.querySelector<HTMLInputElement>("input[type=radio]")!.click());
  await act(async () => button("Save rule").click());
  expect(save).toHaveBeenCalledWith("chat","v1",expect.objectContaining({mode:"Manual",pinned:"a/model"}));
  expect(host.textContent).toContain("changed elsewhere");
  expect(host.querySelector<HTMLSelectElement>("select")!.disabled).toBe(true);
  act(() => button("Discard draft").click());
  expect(host.querySelectorAll("select")[1].value).toBe("Default");
});
it("previews trial costs without saving or including them in the policy", async () => {
  const preview = vi.spyOn(api,"previewProviderRouting").mockResolvedValue({key:"a/model",costUsd:0.2,quotedUsd:0.26});
  const save = vi.spyOn(api,"updateProviderRouting");
  await load("Smart");
  act(() => host.querySelector<HTMLInputElement>("input[type=checkbox]")!.click());
  const cost = host.querySelector<HTMLInputElement>("[placeholder=Optional]")!;
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype,"value")!.set!.call(cost,"0.2");
    cost.dispatchEvent(new Event("input",{bubbles:true}));
  });
  await act(async () => button("Preview selection").click());
  expect(preview).toHaveBeenCalledWith("chat",expect.objectContaining({mode:"Smart"}),{"a/model":0.2});
  expect(host.textContent).toContain("$0.26");
  expect(save).not.toHaveBeenCalled();
});
