// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { newSpeaker, speakersReady } from "./QuickVoices";
import { QuickReview } from "./MovieOutput";
import { MovieRouteCheck } from "./MovieRouteCheck";
import { api, request, type MovieProject, type ProviderRule } from "@/lib/api";

const state = vi.hoisted(()=>({status:"Succeeded"}));
vi.mock("./LocaleProvider",()=>({useLocale:()=>({locale:"en",languagePackId:"en"})}));
vi.mock("@/lib/api",()=>({
  request:vi.fn(async()=>({managed:true,options:[{quality:"Standard",resolution:"720p",maximum:30,amounts:{10:1}}]})),
  api:{
    getMovieCastVoices:async()=>({available:true,eleven:true,languages:["en"],languageNames:{en:"English"},voices:[]}),
    getMovieShotDialogue:async()=>[{id:"l",speakerName:"Alex",movieCharacterId:"actor",
      text:"Hello",language:"en",startMilliseconds:0,endMilliseconds:9000,
      selectedTakeId:state.status==="Selected"?"take":null,
      takes:[{id:"take",label:"Take 1",status:state.status,assetId:"sample"}]}],
    shotSpeech:async()=>({recorded:state.status==="Selected"}),
    approveMovieDialogueTake:vi.fn(async()=>{state.status="Approved";}),
    selectMovieDialogueTake:vi.fn(async()=>{state.status="Selected";}),
    checkMovieRoute:vi.fn(async()=>({paused:false,results:[
      {quality:"Fast"},{quality:"Standard",model:"Example",cost:1,maximum:1.3},{quality:"Cinematic"}]}))
  }
}));

it("validates the full timing window and voice of every speaker",()=>{
  const actor={...newSpeaker("ku",10),name:"Alex",text:"Hello",voice:"eleven:Caleb"};
  expect(actor.language).toBe("ckb");
  expect(speakersReady([actor],10)).toBe(true);
  expect(speakersReady([actor,{...actor,voice:"other"}],10)).toBe(false);
  expect(speakersReady([actor],5)).toBe(false);
  expect(speakersReady([],10)).toBe(false);
});

it("keeps the video quote locked until listening, approval and selection are complete",async()=>{
  const movie={id:"m",durationSeconds:10,language:"en",mode:"Quick",aspectRatio:"16:9",
    outputSettings:{voiceover:true,quality:"Standard",audio:false,resolution:"720p"},
    characters:[{id:"actor",castVoiceId:"eleven:Caleb"}],scenes:[{shots:[{id:"clip",durationSeconds:10}]}]} as unknown as MovieProject;
  const host=document.createElement("div");
  const root=createRoot(host);
  const button=(label:string)=>Array.from(host.querySelectorAll("button")).find(b=>b.textContent?.includes(label));
  try {
    await act(async()=>root.render(<QuickReview project={movie} checked started={vi.fn()}/>));
    expect(host.textContent).toContain("Character voices");
    expect(host.textContent).toContain("Review your dialogue");
    expect(host.textContent).not.toMatch(/eleven|magi[- ]?2|runway/i);
    expect(button("Review cost")).toBeUndefined();
    expect(button("Approve voice take")?.disabled).toBe(true);
    await act(async()=>{host.querySelector("audio")!.dispatchEvent(new Event("ended"));});
    await act(async()=>button("Approve voice take")!.click());
    expect(api.approveMovieDialogueTake).toHaveBeenCalledOnce();
    expect(button("Review cost")).toBeUndefined();
    await act(async()=>button("Select for movie")!.click());
    expect(button("Review cost")?.disabled).toBe(false);
    expect(button("Confirm paid render")).toBeUndefined();
  } finally {await act(async()=>root.unmount());}
});

it("requires explicit silence even on older automatic-audio drafts before asking for a video quote",async()=>{
  const movie={id:"m",durationSeconds:10,language:"en",mode:"Quick",aspectRatio:"16:9",
    outputSettings:{voiceover:false,quality:"Standard",audio:true,resolution:"720p"}} as unknown as MovieProject;
  const host=document.createElement("div");
  const root=createRoot(host);
  const cost=()=>Array.from(host.querySelectorAll("button")).find(b=>b.textContent?.includes("Review cost"));
  try {
    await act(async()=>root.render(<QuickReview project={movie} checked started={vi.fn()}/>));
    expect(host.textContent).not.toMatch(/automatic sound/i);
    expect(cost()).toBeUndefined();
    const confirm=host.querySelector<HTMLInputElement>('input[type="checkbox"]')!;
    await act(async()=>confirm.click());
    expect(cost()?.disabled).toBe(false);
    vi.mocked(request).mockResolvedValueOnce({maximumUsd:1,fingerprint:"silence"});
    await act(async()=>cost()!.click());
    expect(request).toHaveBeenLastCalledWith("/api/movie-studio/output/m/quick",
      expect.objectContaining({body:JSON.stringify({confirm:false,confirmNoSpeech:true})}),true,false,false);
    expect(host.textContent).toContain("Confirm paid render");
    await act(async()=>confirm.click());
    expect(host.textContent).not.toContain("Confirm paid render");
  } finally {await act(async()=>root.unmount());}
});

it("checks a draft without saving and removes old results after changes",async()=>{
  const host=document.createElement("div");
  const root=createRoot(host);
  const rule={mode:"Smart"} as ProviderRule;
  try {
    await act(async()=>root.render(<MovieRouteCheck rule={rule} valid/>));
    await act(async()=>host.querySelector("button")!.click());
    expect(api.checkMovieRoute).toHaveBeenCalledWith(rule,10,"16:9","720p");
    expect(host.textContent).toContain("Example");
    expect(host.textContent).toContain("No eligible model");
    await act(async()=>root.render(<MovieRouteCheck rule={{...rule,mode:"Economy"}} valid/>));
    expect(host.textContent).not.toContain("Example");
  } finally {await act(async()=>root.unmount());}
});
