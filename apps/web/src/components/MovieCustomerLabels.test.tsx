// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { defaults } from "@/lib/movieOutput";
import { MovieCastVoicePicker } from "./MovieCastVoicePicker";
import { MovieSettings } from "./MovieOutput";
import { newSpeaker, QuickVoices } from "./QuickVoices";

const state = vi.hoisted(() => ({ pack: "en", available: true }));
vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ locale: state.pack, languagePackId: state.pack }) }));
vi.mock("@/lib/api", () => ({ api: {
  getMovieCastVoices: async () => ({
    available: true, eleven: state.available, languages: ["en", "ckb"], legacyLanguages: ["en"],
    voices: state.available ? [{ id: "eleven:Caleb", label: "Caleb" }] : [],
  }),
} }));

function checkVisibleCopy(host: HTMLElement) {
  const labels = Array.from(host.querySelectorAll("[label], [aria-label], [title]"),
    e => [e.getAttribute("label"), e.getAttribute("aria-label"), e.getAttribute("title")].join(" "));
  expect([host.textContent, ...labels].join(" ")).not.toMatch(/eleven|runway|magi[- ]?2|seedance|\bmodel\b|نموذج|مۆدێل|模型/i);
}

it.each([
  ["en", "Automatic sound", "Character voices"],
  ["ar", "صوت تلقائي", "أصوات الشخصيات"],
  ["ku", "دەنگی خۆکار", "دەنگی کەسایەتییەکان"],
  ["zh-CN", "自动配声", "角色配音"],
])("uses the same customer labels in the sound tabs and summary in %s", async (pack, automatic, cast) => {
  state.pack = pack;
  state.available = true;
  const host = document.createElement("div");
  const root = createRoot(host);
  const pause = vi.spyOn(HTMLMediaElement.prototype, "pause").mockImplementation(() => {});
  const onChange = vi.fn();
  const render = (voiceover: boolean) => {
    const value = { ...defaults, voiceover, audio: !voiceover };
    return act(async () => root.render(<>
      <MovieSettings value={value} onChange={onChange} seconds={10} ratio="16:9"
        menu={{ managed: false, options: [{ resolution: "720p", quality: "Standard", maximum: 30, amounts: {} }] }} />
      <QuickVoices value={value} onChange={onChange} seconds={10} language="en" locked={false}
        lines={[{ ...newSpeaker("en", 10), voice: "eleven:Caleb" }]} onLines={vi.fn()} />
    </>));
  };
  try {
    await render(false);
    expect(host.querySelector("[aria-live]")?.textContent).toContain(automatic);
    expect(Array.from(host.querySelectorAll("button[aria-pressed=true]"), b => b.textContent)).toContain(automatic);
    checkVisibleCopy(host);
    const button = Array.from(host.querySelectorAll("button")).find(b => b.textContent === cast)!;
    await act(async () => button.click());
    expect(onChange).toHaveBeenCalledWith({ ...defaults, audio: false, voiceover: true });
    await render(true);
    expect(host.querySelector("[aria-live]")?.textContent).toContain(cast);
    expect(host.querySelector("optgroup option")?.textContent).toBe("Caleb");
    expect(host.querySelector<HTMLOptionElement>("optgroup option")?.value).toBe("eleven:Caleb");
    checkVisibleCopy(host);
  } finally { await act(async () => root.unmount()); pause.mockRestore(); }
});

it("keeps a missing saved voice ID internal and explains unavailable and incompatible choices", async () => {
  state.pack = "en";
  state.available = false;
  const host = document.createElement("div");
  const root = createRoot(host);
  try {
    await act(async () => root.render(<MovieCastVoicePicker movieId="quick" elevenOnly value="eleven:missing" onChange={vi.fn()} />));
    expect(host.querySelector("select")?.value).toBe("eleven:missing");
    expect(host.textContent).toContain("Saved voice");
    expect(host.textContent).toContain("currently unavailable");
    checkVisibleCopy(host);
    await act(async () => root.render(<MovieCastVoicePicker movieId="full" language="ckb" value="runway:v4:retired" onChange={vi.fn()} />));
    expect(host.textContent).toContain("Choose a recommended voice");
    checkVisibleCopy(host);
  } finally { await act(async () => root.unmount()); }
});
