// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { api, ApiError } from "@/lib/api";
import { LocaleProvider } from "./LocaleProvider";
import { MusicMarginSetting } from "./MusicMarginSetting";

let root: Root;
let container: HTMLDivElement;

beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
});

afterEach(() => {
  act(() => root.unmount());
  container.remove();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

async function renderPricing() {
  await act(async () => root.render(<LocaleProvider><MusicMarginSetting /></LocaleProvider>));
}

function editMargin(value: string) {
  const field = container.querySelector("input")!;
  act(() => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(field, value);
    field.dispatchEvent(new Event("input", { bubbles: true }));
  });
}

it("submits only a changed, valid percentage and retains fractional precision", async () => {
  vi.spyOn(api, "musicMargin").mockResolvedValue({ minimumMarginPercent: 30 });
  const save = vi.spyOn(api, "updateMusicMargin").mockResolvedValue({ minimumMarginPercent: 32.5 });
  await renderPricing();
  const button = container.querySelector<HTMLButtonElement>('button[type="submit"]')!;
  expect(button.disabled).toBe(true);
  editMargin("101");
  expect(button.disabled).toBe(true);
  expect(container.querySelector("input")?.getAttribute("aria-invalid")).toBe("true");
  editMargin("32.5");
  expect(button.disabled).toBe(false);
  await act(async () => button.click());
  expect(save).toHaveBeenCalledExactlyOnceWith(32.5, 30);
  expect(container.querySelector('[role="status"]')?.textContent).toBe("Margin saved.");
  expect(button.disabled).toBe(true);
});

it("reloads the current value after a conflicting edit and hides a revoked owner control", async () => {
  const read = vi.spyOn(api, "musicMargin").mockResolvedValueOnce({ minimumMarginPercent: 30 })
    .mockRejectedValueOnce(new ApiError(403, "Forbidden"));
  vi.spyOn(api, "updateMusicMargin").mockRejectedValueOnce(new ApiError(409, "Conflict"));
  await renderPricing();
  editMargin("35");
  await act(async () => container.querySelector("button")!.click());
  expect(container.querySelector('[role="alert"]')?.textContent).toContain("Reload the current value");
  await act(async () => container.querySelector("button")!.click());
  expect(read).toHaveBeenCalledTimes(2);
  expect(container.querySelector("section")).toBeNull();
});
