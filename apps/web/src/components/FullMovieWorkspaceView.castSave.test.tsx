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
  requests.getMovieCastVoices.mockResolvedValue({ available: true, voices: [{ id: "runway:v4:Miriam", label: "Miriam" }], languages: ["ar"] });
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
    voice.value = "runway:v4:Miriam";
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
  expect(voice.value).toBe("runway:v4:Miriam");
  requests.getMovieCharacterDetail.mockResolvedValue({ character: {
    id: "mother", name: "Mother", description: "Speaks off camera.", castVoiceId: voice.value,
    referenceAssetIds: ["frame"], states: [], relationships: [], continuityLocks: [],
  } });
  await act(async () => save().click());
  expect(requests.addMovieCharacter).toHaveBeenLastCalledWith("movie", expect.objectContaining({
    name: "Mother", description: "Speaks off camera.", castVoiceId: "runway:v4:Miriam", referenceAssetIds: ["frame"],
  }));
  expect(row().textContent).toContain("Character card saved.");
});

function cardButton(label: string) {
  const button = Array.from(host.querySelectorAll<HTMLButtonElement>(".movie-cast-editor button"))
    .find(item => item.textContent?.trim() === label);
  if (!button) throw new Error(`Missing character action: ${label}`);
  return button;
}

const nameField = () => host.querySelector<HTMLInputElement>('input[name="name"]')!;
const descriptionField = () => host.querySelector<HTMLTextAreaElement>('textarea[name="description"]')!;
const voiceField = () => host.querySelector<HTMLSelectElement>(".movie-cast-voices select")!;
const selectedCard = () => host.querySelector('.movie-cast-card[aria-pressed="true"] strong')?.textContent;

async function mountWithLead() {
  const lead = {
    id: "lead", name: "Lead", description: "The driver.", role: "Lead", wardrobe: "Leather jacket",
    referenceAssetId: "frame", referenceAssetIds: ["frame"], castVoiceId: "runway:v4:Miriam",
    speechLanguage: "ar", states: [], relationships: [], continuityLocks: [{ fieldKey: "name", lockedValue: "Lead" }],
  };
  const friend = {
    id: "friend", name: "Friend", description: "The passenger.", referenceAssetId: null,
    referenceAssetIds: [], states: [], relationships: [], continuityLocks: [],
  };
  const characters = [lead, friend];
  let count = 1;
  requests.getMovieCast.mockImplementation(async () => ({
    project: { id: "movie", workspaceId: "workspace" },
    characters: characters.slice(0, count).map(c => ({
      ...c, relationshipTypes: [], stateCount: 0, lockedFactCount: c.continuityLocks.length, referenceAssetCount: c.referenceAssetIds.length,
    })),
  }));
  requests.getMovieCharacterDetail.mockImplementation(async (id: string) => ({ character: characters.find(c => c.id === id) }));
  requests.addMovieCharacter.mockImplementation(async () => { count = 2; return friend; });
  await act(async () => root.render(<CastModule projectId="movie" />));
}

it("opens an independent blank character and cancels back to the selected card without writing", async () => {
  await mountWithLead();
  expect(nameField().disabled).toBe(true);
  await enter(descriptionField(), "Unsaved edit");
  await act(async () => cardButton("Add character").click());
  expect(selectedCard()).toBeUndefined();
  expect(document.activeElement).toBe(nameField());
  expect(nameField().disabled).toBe(false);
  expect(nameField().value).toBe("");
  expect(descriptionField().value).toBe("");
  expect(voiceField().value).toBe("");
  expect(host.querySelector(".movie-cast-asset.is-selected")).toBeNull();
  expect(host.querySelector(".movie-production-sheet")).toBeNull();
  await enter(nameField(), "Friend");
  await act(async () => cardButton("Cancel").click());
  expect(selectedCard()).toBe("Lead");
  expect(nameField().disabled).toBe(true);
  expect(descriptionField().value).toBe("Unsaved edit");
  expect(voiceField().value).toBe("runway:v4:Miriam");
  expect(host.querySelector(".movie-cast-asset.is-selected")).toBeTruthy();
  expect(requests.updateMovieCharacter).not.toHaveBeenCalled();
  expect(requests.addMovieCharacter).not.toHaveBeenCalled();
});

it("creates a second character, keeps the original lock and references, and edits the new record by ID", async () => {
  await mountWithLead();
  await act(async () => cardButton("Add character").click());
  await enter(nameField(), "Friend");
  await enter(descriptionField(), "The passenger.");
  await act(async () => cardButton("Save character card").click());
  expect(requests.updateMovieCharacter).not.toHaveBeenCalled();
  expect(requests.addMovieCharacter).toHaveBeenCalledTimes(1);
  const [projectId, input] = requests.addMovieCharacter.mock.calls[0];
  expect(projectId).toBe("movie");
  expect(input).toMatchObject({ name: "Friend", description: "The passenger.", wardrobe: "", referenceAssetId: null, referenceAssetIds: [] });
  expect(input.castVoiceId).toBeFalsy();
  expect(input.speechLanguage).toBeFalsy();
  expect(host.querySelectorAll(".movie-cast-card")).toHaveLength(2);
  expect(selectedCard()).toBe("Friend");
  expect(nameField().disabled).toBe(false);
  requests.updateMovieCharacter.mockResolvedValueOnce({ id: "friend" });
  await act(async () => cardButton("Save character card").click());
  expect(requests.updateMovieCharacter).toHaveBeenCalledWith("friend", expect.objectContaining({ name: "Friend" }));
  await act(async () => host.querySelector<HTMLButtonElement>(".movie-cast-card")!.click());
  expect(selectedCard()).toBe("Lead");
  expect(nameField().disabled).toBe(true);
  expect(voiceField().value).toBe("runway:v4:Miriam");
  expect(host.querySelector(".movie-cast-asset.is-selected")).toBeTruthy();
});

it("retains a failed new draft and targets its saved ID if the roster refresh fails", async () => {
  await mountWithLead();
  await act(async () => cardButton("Add character").click());
  await enter(nameField(), "Friend");
  await enter(descriptionField(), "The passenger.");
  requests.addMovieCharacter.mockRejectedValueOnce(new Error("Try again."));
  await act(async () => cardButton("Save character card").click());
  expect(nameField().value).toBe("Friend");
  expect(selectedCard()).toBeUndefined();
  expect(host.querySelector(".movie-cast-save-row")?.textContent).toContain("Try again.");
  requests.getMovieCast.mockRejectedValueOnce(new Error("Refresh failed."));
  await act(async () => cardButton("Save character card").click());
  expect(host.querySelector(".movie-cast-save-row")?.textContent).toContain("Reopen Cast");
  expect(nameField().value).toBe("Friend");
  expect(requests.updateMovieCharacter).not.toHaveBeenCalled();
  requests.updateMovieCharacter.mockResolvedValueOnce({ id: "friend" });
  await act(async () => cardButton("Save character card").click());
  expect(requests.addMovieCharacter).toHaveBeenCalledTimes(2);
  expect(requests.updateMovieCharacter).toHaveBeenCalledWith("friend", expect.objectContaining({ name: "Friend" }));
  expect(selectedCard()).toBe("Friend");
});
