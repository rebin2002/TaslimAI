// @vitest-environment jsdom
import { act, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, expect, it, vi } from "vitest";
import { api } from "@/lib/api";
import { prepareVoiceRecording } from "@/lib/movieVoiceRecording";
import { MovieCastVoicePicker } from "./MovieCastVoicePicker";

vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ locale: "en" }) }));
vi.mock("@/lib/movieVoiceRecording", () => ({ prepareVoiceRecording: vi.fn() }));
vi.mock("@/lib/api", () => ({ api: { getMovieCastVoices: vi.fn(), quoteMoviePrivateVoice: vi.fn(), createMoviePrivateVoice: vi.fn() } }));

let root: Root;
afterEach(async () => { await act(async () => root.unmount()); vi.restoreAllMocks(); vi.clearAllMocks(); });
const privateId = "private:ad568ec4-26fe-4916-afb2-385e84ebad55";
async function mount() {
  vi.mocked(api.getMovieCastVoices).mockResolvedValue({ available: true, canCreatePrivateVoice: true, languages: ["en"],
    voices: [{ id: "runway:v4:Arjun", label: "Arjun", locale: null }], privateVoices: [{ id: privateId, label: "My actor", status: "ready" }] });
  const host = document.createElement("div");
  root = createRoot(host);
  function Cast() {
    const [voice, setVoice] = useState("runway:v4:Arjun");
    return <MovieCastVoicePicker movieId="movie" value={voice} onChange={setVoice} />;
  }
  await act(async () => root.render(<Cast />));
  return host;
}

it("plays the chosen stock recording and switches to the signed-in account’s private sample", async () => {
  const play = vi.spyOn(HTMLMediaElement.prototype, "play").mockImplementation(async function (this: HTMLMediaElement) { this.dispatchEvent(new Event("play")); });
  const pause = vi.spyOn(HTMLMediaElement.prototype, "pause").mockImplementation(() => {});
  const host = await mount();
  const preset = host.querySelector("audio")!;
  expect(preset.src).toMatch(/text-to-speech-voice-samples\/Arjun\.mp3$/);
  await act(async () => host.querySelector<HTMLButtonElement>('button[aria-label="Play sample · Arjun"]')!.click());
  expect(play).toHaveBeenCalledOnce();
  expect(host.querySelector('button[aria-label="Stop sample · Arjun"]')).toBeTruthy();
  await act(async () => { const select = host.querySelector("select")!; select.value = privateId; select.dispatchEvent(new Event("change", { bubbles: true })); });
  expect(pause).toHaveBeenCalled();
  const personal = host.querySelector("audio")!;
  expect(personal.src).toContain("/private-voices/" + privateId.slice(8) + "/sample");
  expect(personal.crossOrigin).toBe("use-credentials");
  expect(api.quoteMoviePrivateVoice).not.toHaveBeenCalled();
  expect(api.createMoviePrivateVoice).not.toHaveBeenCalled();
});

it("accepts a recording and requires both consent and a second click on the quoted price", async () => {
  vi.spyOn(HTMLMediaElement.prototype, "pause").mockImplementation(() => {});
  vi.stubGlobal("URL", class extends URL { static createObjectURL() { return "blob:example"; } static revokeObjectURL() {} });
  const wav = new Blob(["fixture"], { type: "audio/wav" });
  vi.mocked(prepareVoiceRecording).mockResolvedValue(wav);
  vi.mocked(api.quoteMoviePrivateVoice).mockResolvedValue({ maximumUsd: 0.5 });
  vi.mocked(api.createMoviePrivateVoice).mockResolvedValue({ id: privateId });
  const host = await mount();
  await act(async () => host.querySelector<HTMLButtonElement>('button[aria-expanded="false"]')!.click());
  const box = host.querySelector("fieldset")!;
  expect(box.textContent).toContain("Record with microphone");
  const name = box.querySelector("input")!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(name, "My actor");
    name.dispatchEvent(new Event("input", { bubbles: true }));
    const file = box.querySelector<HTMLInputElement>('input[type="file"]')!;
    Object.defineProperty(file, "files", { value: [new File(["mp3"], "actor.mp3", { type: "audio/mpeg" })] });
    file.dispatchEvent(new Event("change", { bubbles: true }));
  });
  const submit = box.querySelector<HTMLButtonElement>("button.is-primary")!;
  expect(submit.disabled).toBe(true);
  await act(async () => box.querySelector<HTMLInputElement>('input[type="checkbox"]')!.click());
  await act(async () => submit.click());
  expect(api.quoteMoviePrivateVoice).toHaveBeenCalledWith("movie");
  expect(submit.textContent).toContain("0.50");
  expect(api.createMoviePrivateVoice).not.toHaveBeenCalled();
  await act(async () => submit.click());
  expect(api.createMoviePrivateVoice).toHaveBeenCalledWith("movie", expect.any(String), "My actor", 0.5, wav);
  vi.unstubAllGlobals();
});

it("scopes dialects to each actor and clears an incompatible dialect on language change", async () => {
  vi.mocked(api.getMovieCastVoices).mockResolvedValue({
    available: true, languages: ["en", "ar", "ckb"], voices: [{ id: "eleven:Talia", label: "Talia", locale: null }],
    languageNames: { en: "English", ar: "Arabic", ckb: "Kurdish" }, eleven: true,
    dialects: { en: ["British"], ar: ["Iraqi"], ckb: ["Sorani", "Erbil Sorani"] },
  });
  const host = document.createElement("div");
  root = createRoot(host);
  function Cast() {
    const [profile, set] = useState(["ar", "Iraqi"]);
    return <MovieCastVoicePicker movieId="movie" value="eleven:Talia" onChange={() => {}}
      language={profile[0]} dialect={profile[1]} onSpeech={(language, accent) => set([language, accent])} />;
  }
  await act(async () => root.render(<Cast />));
  const [language, dialect] = Array.from(host.querySelectorAll("select"));
  expect(dialect.value).toBe("Iraqi");
  await act(async () => { language.value = "ckb"; language.dispatchEvent(new Event("change", { bubbles: true })); });
  expect(language.selectedOptions[0].textContent).toBe("Kurdish");
  expect(dialect.value).toBe("");
  expect(dialect.textContent).not.toContain("Iraqi");
  expect(dialect.textContent).toContain("Erbil Sorani");
  expect(host.querySelector("audio")?.src).toContain("dialogue/samples/eleven%3ATalia");
  expect(api.quoteMoviePrivateVoice).not.toHaveBeenCalled();
});

it("labels each voice and filters without silently recasting the character", async () => {
  vi.spyOn(HTMLMediaElement.prototype, "pause").mockImplementation(() => {});
  const change = vi.fn();
  const host = document.createElement("div");
  root = createRoot(host);
  const catalog = { available:true, eleven:true, languages:["en"], voices:[
    {id:"eleven:Talia",label:"Talia · Warm",locale:null,gender:"female"},
    {id:"eleven:Caleb",label:"Caleb · Steady",locale:null,gender:"male"},
    {id:"eleven:Baxter",label:"Baxter · Calm",locale:null,gender:"male"},
  ] };
  await act(async () => root.render(<MovieCastVoicePicker movieId="quick" elevenOnly sharedCatalog={catalog}
    value="eleven:Talia" onChange={change} />));
  const select = host.querySelector("select")!;
  expect(select.selectedOptions[0].textContent).toBe("Talia · Female · Warm");
  const male = Array.from(host.querySelectorAll("button")).find(b=>b.textContent==="Male")!;
  await act(async () => male.click());
  expect(select.value).toBe("eleven:Talia");
  expect(select.querySelector("optgroup")?.textContent).not.toContain("Talia");
  const search = host.querySelector<HTMLInputElement>('input[type="search"]')!;
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(search,"calm");
    search.dispatchEvent(new Event("input",{bubbles:true}));
  });
  expect(select.querySelector("optgroup")?.textContent).toBe("Baxter · Male · Calm");
  expect(change).not.toHaveBeenCalled();
  expect(host.querySelector("audio")?.src).toContain("eleven%3ATalia");
  await act(async () => { select.value="eleven:Baxter"; select.dispatchEvent(new Event("change",{bubbles:true})); });
  expect(change).toHaveBeenCalledWith("eleven:Baxter");
});
