// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";
import { api, type MovieDialogueLine, type MovieProject, type MovieShot } from "@/lib/api";
import { MovieDialogueRoom } from "./MovieShotDialogue";

vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ locale: "en" }) }));
vi.mock("@/lib/api", () => ({ api: {
  getMovieCastVoices: vi.fn(), getMovieShotDialogue: vi.fn(), quoteMovieDialogue: vi.fn(),
  queueMovieDialogueTake: vi.fn(), addMovieShotDialogue: vi.fn(),
} }));
let root: Root;
afterEach(async () => { await act(async () => root.unmount()); vi.clearAllMocks(); });

describe("movie dialogue", () => {
  it("opens a late shot on demand and confirms the cast and estimate before requesting speech", async () => {
    const longDescription = "The refrigerator stays in view. ".repeat(12) + "The hand leaves the bowl on the island.";
    const shots = Array.from({ length: 80 }, (_, i) => ({
      id: "shot-" + (i + 1), sequence: i + 1, durationSeconds: 6,
      title: i === 79 ? "Setting the bowl down" : null,
      description: i === 0 || i === 79 ? longDescription : "Kitchen", dialogue: 'Mother, off camera: «أهلاً»', takes: [],
    } as unknown as MovieShot));
    const movie = { mode: "Full", language: "ar", characters: [{ id: "actor", name: "Mother", castVoiceId: "runway:v4:Maya" }],
      scenes: [{ id: "scene", sequence: 1, title: "Kitchen", shots }] } as unknown as MovieProject;
    const line = { id: "line", sequence: 1, speakerName: "Mother", text: "أهلاً", startMilliseconds: 0,
      endMilliseconds: 6000, movieCharacterId: "actor", takes: [] } as unknown as MovieDialogueLine;
    vi.mocked(api.getMovieCastVoices).mockResolvedValue({ available: true, languages: ["en", "ar"],
      voices: [{ id: "runway:v4:Maya", label: "Maya", locale: null }] });
    vi.mocked(api.getMovieShotDialogue).mockResolvedValue([line]);
    vi.mocked(api.quoteMovieDialogue).mockResolvedValue({ estimatedUsd: 0.01, castVoiceId: "runway:v4:Maya" });
    const host = document.createElement("div");
    root = createRoot(host);
    await act(async () => root.render(<MovieDialogueRoom movie={movie} />));
    const picker = host.querySelector("details")!;
    const lastShot = Array.from(picker.querySelectorAll("button")).find(button => button.textContent?.startsWith("Shot 80"))!;
    expect(lastShot.textContent).toBe("Shot 80 – Setting the bowl down");
    expect(picker.textContent).not.toContain(longDescription);
    expect(picker.querySelector("summary")?.textContent).toMatch(/^Shot 01 – The refrigerator.*…$/u);
    await act(async () => { picker.open = true; lastShot.click(); });
    expect(picker.open).toBe(false);
    expect(picker.querySelector("summary")?.textContent).toBe("Shot 80 – Setting the bowl down");
    expect(api.getMovieShotDialogue).not.toHaveBeenCalled();
    const details = Array.from(host.querySelectorAll("details")).find(d => d.querySelector("summary")?.textContent?.startsWith("Dialogue & voice"))!;
    await act(async () => { details.open = true; details.dispatchEvent(new Event("toggle")); });
    expect(api.getMovieShotDialogue).toHaveBeenCalledWith("shot-80");
    expect(host.querySelector("textarea")!.value).toBe("أهلاً");
    const button = (name: string) => Array.from(host.querySelectorAll("button")).find(b => b.textContent === name)!;
    expect(host.querySelector("video")).toBeNull();
    await act(async () => button("Test dialogue · Check price").click());
    expect(api.quoteMovieDialogue).toHaveBeenCalledWith("line");
    expect(host.textContent).toContain("This will not generate a video");
    expect(api.queueMovieDialogueTake).not.toHaveBeenCalled();
    await act(async () => button("Confirm voice estimate · Maya · USD 0.01").click());
    expect(api.queueMovieDialogueTake).toHaveBeenCalledWith("line", { maximumEstimatedUsd: 0.01, expectedCastVoiceId: "runway:v4:Maya" }, expect.any(String));
  });
});
