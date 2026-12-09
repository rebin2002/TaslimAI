// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import type { MovieDialogueLine } from "@/lib/api";
import { loadPreviewVoices } from "@/lib/moviePreviewAudio";
import { MovieVoicedPreview } from "./MovieVoicedPreview";

vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ locale: "en" }) }));
vi.mock("@/lib/moviePreviewAudio", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/moviePreviewAudio")>(),
  loadPreviewVoices: vi.fn(),
}));

it("keeps the picture paused until the selected recording is available and can retry the same take", async () => {
  const lines = [
    { selectedTakeId: "saved", startMilliseconds: 0, endMilliseconds: 5000, takes: [{ id: "saved", assetId: "voice" }] },
    { selectedTakeId: null, startMilliseconds: 0, endMilliseconds: 5000, takes: [] },
  ] as MovieDialogueLine[];
  const host = document.createElement("div");
  const root = createRoot(host);
  const play = vi.spyOn(HTMLMediaElement.prototype, "play").mockResolvedValue();
  let finishLoading!: (buffers: Map<string, AudioBuffer>) => void;
  vi.mocked(loadPreviewVoices).mockRejectedValueOnce(new Error("Recording unavailable"))
    .mockImplementationOnce(() => new Promise(resolve => { finishLoading = resolve; }));
  try {
    await act(async () => root.render(<MovieVoicedPreview picture="picture" lines={lines} />));
    const video = host.querySelector("video")!;
    expect(video.controls).toBe(false);
    const retry = host.querySelector("button")!;
    expect(retry.textContent).toBe("Retry loading voices");
    await act(async () => retry.click());
    expect(host.querySelector("button")?.disabled).toBe(true);
    await act(async () => finishLoading(new Map()));
    expect(host.querySelector("button")?.textContent).toContain("Play with dialogue");
    expect(host.querySelector("button")?.disabled).toBe(false);
    expect(loadPreviewVoices).toHaveBeenLastCalledWith([{ asset: "voice", start: 0, end: 5 }], expect.any(AbortSignal));
    expect(play).not.toHaveBeenCalled();
    expect(host.querySelector("audio")).toBeNull();
  } finally {
    await act(async () => root.unmount());
    play.mockRestore();
  }
});
