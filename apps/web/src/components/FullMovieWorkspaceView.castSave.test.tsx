// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { translate } from "@/lib/i18n";
import { CastModule } from "./FullMovieWorkspaceView";

const requests = vi.hoisted(() => ({
  getMovieCast: vi.fn(), getMovieCastVoices: vi.fn(), listAssets: vi.fn(),
  addMovieCharacter: vi.fn(), updateMovieCharacter: vi.fn(), getMovieCharacterDetail: vi.fn(),
}));
vi.mock("@/lib/api", async importOriginal => ({ ...await importOriginal<typeof import("@/lib/api")>(), api: requests }));
vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ locale: "en", t: (key: string) => translate("en", key) }) }));

let host: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  vi.spyOn(HTMLMediaElement.prototype, "pause").mockImplementation(() => {});
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
  requests.getMovieCast.mockResolvedValue({ project: { id: "movie", workspaceId: "workspace" }, characters: [] });
  requests.listAssets.mockResolvedValue({ items: [{ id: "frame", name: "Source frame" }] });
  requests.getMovieCastVoices.mockResolvedValue({ available: true, eleven: true, voices: [{ id: "eleven:Miriam", label: "Miriam" }], languages: ["ar"] });
});
afterEach(async () => { await act(async () => root.unmount()); host.remove(); vi.restoreAllMocks(); vi.resetAllMocks(); vi.unstubAllGlobals(); });

async function enter(control: HTMLInputElement | HTMLTextAreaElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(control), "value")!.set!.call(control, value);
    control.dispatchEvent(new Event("input", { bubbles: true }));
  });
}

it("identifies missing fields, focuses each one, retains the cast choice and reports the save result beside the button", async () => {
  await act(async () => root.render(<CastModule projectId="movie" />));
  const row = () => host.querySelector<HTMLElement>(".movie-cast-save-row")!;
  const save = () => row().querySelector("button")!;
  const name = host.querySelector<HTMLInputElement>('input[name="name"]')!;
  const description = host.querySelector<HTMLTextAreaElement>('textarea[name="description"]')!;
  const voice = host.querySelector<HTMLSelectElement>(".movie-cast-voices select")!;
  expect(name.required && description.required).toBe(true);
  await act(async () => {
    voice.value = "eleven:Miriam";
    voice.dispatchEvent(new Event("change", { bubbles: true }));
    host.querySelector<HTMLButtonElement>(".movie-cast-asset")!.click();
  });
  await act(async () => save().click());
  expect(document.activeElement).toBe(name);
  expect(row().textContent).toContain("Enter a name and a story description");
  await enter(name, "  Mother  ");
  await enter(description, "  ");
  await act(async () => save().click());
  expect(document.activeElement).toBe(description);
  expect(row().textContent).toContain("Enter a story description");
  expect(requests.addMovieCharacter).not.toHaveBeenCalled();
  await enter(description, "Speaks off camera.");
  requests.addMovieCharacter.mockRejectedValueOnce(new Error("Reference is unavailable.")).mockResolvedValueOnce({ id: "mother" });
  await act(async () => save().click());
  expect(row().textContent).toContain("Reference is unavailable.");
  expect(voice.value).toBe("eleven:Miriam");
  requests.getMovieCharacterDetail.mockResolvedValue({ character: {
    id: "mother", name: "Mother", description: "Speaks off camera.", castVoiceId: voice.value,
    referenceAssetIds: ["frame"], states: [], relationships: [], continuityLocks: [],
  } });
  await act(async () => save().click());
  expect(requests.addMovieCharacter).toHaveBeenLastCalledWith("movie", expect.objectContaining({
    name: "Mother", description: "Speaks off camera.", castVoiceId: "eleven:Miriam", referenceAssetIds: ["frame"],
  }));
  expect(row().textContent).toContain("Character card saved.");
});
