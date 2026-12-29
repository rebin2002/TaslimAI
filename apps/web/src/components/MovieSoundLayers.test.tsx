// @vitest-environment jsdom
import { act, useState } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { defaults, type Output } from "@/lib/movieOutput";
import { fullSound, MovieSoundLayers } from "./MovieSoundLayers";
import { soundSummary } from "./movieSoundLabels";
import { newSpeaker, QuickVoices } from "./QuickVoices";

vi.mock("./LocaleProvider",()=>({useLocale:()=>({languagePackId:"en",locale:"en"})}));
vi.mock("./MovieCastVoicePicker",()=>({MovieCastVoicePicker:()=>null}));

it.each(["Quick","Full"])("%s mixes independent layers, preserves the script and resets to silent",async mode=>{
  const host = document.createElement("div");
  const root = createRoot(host);
  const actor={...newSpeaker("en",8),name:"Nora",text:"Wait for me!"};
  function Mixer(){
    const [output,setOutput]=useState<Output>(mode==="Full"?fullSound(defaults):{...defaults,voiceover:true});
    return <>{mode==="Quick" ?
      <QuickVoices value={output} seconds={8} lines={[actor]} onLines={vi.fn()} onChange={setOutput} locked={false} language="en"/> :
      <MovieSoundLayers value={output} onChange={setOutput}/>}
      <output>{soundSummary("en",output)}</output></>;
  }
  const click=async(label:string)=>act(async()=>{
    const button=Array.from(host.querySelectorAll("button")).find(b=>b.textContent===label);
    expect(button).toBeDefined();
    button!.click();
  });
  const summary=()=>host.querySelector("output")!.textContent;
  try {
    await act(async()=>root.render(<Mixer/>));
    expect(summary()).toBe("Character voices");
    await click("Action sound effects");
    await click("Environmental sounds");
    const select=host.querySelector("select")!;
    await act(async()=>{select.value="street";select.dispatchEvent(new Event("change",{bubbles:true}));});
    expect(summary()).toBe("Character voices · Action sound effects · Street hum");
    await click("Character voices");
    expect(summary()).toBe("Action sound effects · Street hum");
    await click("Environmental sounds");
    expect(summary()).toBe("Action sound effects");
    await click("Environmental sounds");
    await click("Action sound effects");
    expect(summary()).toBe("Street hum");
    await click("Character voices");
    expect(summary()).toBe("Character voices · Street hum");
    if(mode==="Quick")expect(host.querySelector("textarea")?.value).toBe(actor.text);
    await click("Silent");
    expect(summary()).toBe("Silent");
    expect(host.querySelectorAll("button[aria-pressed=true]")).toHaveLength(1);
    expect(host.querySelector("select")).toBeNull();
  } finally { await act(async()=>root.unmount()); }
});
