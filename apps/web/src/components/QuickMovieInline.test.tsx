// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { MovieStudioView } from "./MovieStudioView";
import { api, request } from "@/lib/api";

const state=vi.hoisted(()=>({workspace:{id:"workspace"}, push:vi.fn(), take:"", video:vi.fn()}));
vi.mock("next/navigation",()=>({useRouter:()=>({push:state.push}),useSearchParams:()=>new URLSearchParams()}));
vi.mock("next/dynamic",()=>({default:()=>()=>null}));
vi.mock("./AuthProvider",()=>({useAuth:()=>({user:{id:"owner"},workspace:state.workspace})}));
vi.mock("./LocaleProvider",()=>({useLocale:()=>({locale:"en",languagePackId:"en",t:(s:string)=>s})}));
vi.mock("@/lib/api",()=>({
  request:vi.fn(async(url:string,init:RequestInit)=>{
    if (url==="/api/movie-studio/output") return {managed:true,options:[
      {quality:"Standard",resolution:"720p",maximum:30,amounts:{10:1}}]};
    if (url!=="/api/movie-studio/output/movie/quick") throw new Error("Unexpected request");
    const input=JSON.parse(String(init.body));
    state.video(input);
    return input.confirm ? {job:{id:"render",status:"Queued"}} : {maximumUsd:1.04,fingerprint:"video-price",sync:true};
  }),
  api:{
    listProjects:async()=>[], listSavedMovies:async()=>[], getMovieProvider:async()=>({provider:null}),
    createMovieProject:vi.fn(async input=>({project:{...input,id:"movie",clips:[],
      characters:[{id:"pilot",castVoiceId:"cast:01"}],scenes:[{shots:[{id:"shot",durationSeconds:10}]}]},job:null})),
    getMovieCastVoices:async()=>({available:true,scripted:true,languages:["en"],languageNames:{en:"English"},
      dialects:{en:[]},voices:[{id:"cast:01",gender:"male",label:"Sami"}]}),
    getMovieShotDialogue:async()=>[{id:"line",movieCharacterId:"pilot",speakerName:"Man",text:"Almost there!",
      language:"en",startMilliseconds:0,endMilliseconds:10000,selectedTakeId:state.take==="Selected"?"take":null,
      takes:state.take?[{id:"take",status:state.take,label:"Take 1",assetId:"recording",durationMilliseconds:2500}]:[]}],
    shotSpeech:async()=>({recorded:state.take==="Selected"}),
    quoteMovieDialogue:vi.fn(async()=>({estimatedUsd:0.0044,castVoiceId:"cast:01"})),
    queueMovieDialogueTake:vi.fn(async()=>{state.take="Succeeded";}),
    approveMovieDialogueTake:vi.fn(async()=>{state.take="Approved";}),
    selectMovieDialogueTake:vi.fn(async()=>{state.take="Selected";})
  }
}));

it("keeps the brief mounted from voice estimate through selected audio, video confirmation and progress",async()=>{
  const host=document.createElement("div");
  document.body.append(host);
  const root=createRoot(host);
  const find=(label:string)=>Array.from(host.querySelectorAll("button")).find(b=>b.textContent?.includes(label));
  const click=(label:string,twice=false)=>act(async()=>{
    const b=find(label)!;
    b.click();
    if(twice)b.click();
  });
  const type=(el:HTMLInputElement|HTMLTextAreaElement,value:string)=>act(async()=>{
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el),"value")!.set!.call(el,value);
    el.dispatchEvent(new Event("input",{bubbles:true}));
  });
  const scroll=vi.fn();
  const original=HTMLElement.prototype.scrollIntoView;
  HTMLElement.prototype.scrollIntoView=scroll;
  vi.spyOn(HTMLMediaElement.prototype,"pause").mockImplementation(()=>{});
  try {
    await act(async()=>root.render(<MovieStudioView/>));
    const form=host.querySelector("form")!;
    const title=host.querySelector<HTMLInputElement>("#movie-new-brief")!;
    const prompt=host.querySelector<HTMLTextAreaElement>(".movie-field-large textarea")!;
    await type(title,"Sky Hunter");
    await type(prompt,'A pilot speaks.\nMan: “Almost there!”');
    await click("10s");
    expect(find("Generate Voice")?.disabled).toBe(false);
    await click("Generate Voice",true);
    expect(api.createMovieProject).toHaveBeenCalledTimes(1);
    expect(host.querySelector("form")).toBe(form);
    expect(title.matches(":disabled")).toBe(true);
    expect(prompt.value).toContain("Almost there!");
    expect(scroll).toHaveBeenCalled();
    expect(api.quoteMovieDialogue).toHaveBeenCalledExactlyOnceWith("line");
    expect(api.queueMovieDialogueTake).not.toHaveBeenCalled();
    expect(find("Confirm voice estimate")?.textContent).toContain("0.0044");
    await click("Cancel");
    expect(api.queueMovieDialogueTake).not.toHaveBeenCalled();
    expect(find("Confirm voice estimate")).toBeUndefined();
    await click("Test dialogue");
    await click("Confirm voice estimate",true);
    expect(api.queueMovieDialogueTake).toHaveBeenCalledTimes(1);
    expect(find("Approve voice take")?.disabled).toBe(true);
    await act(async()=>{host.querySelector("audio[controls]")!.dispatchEvent(new Event("ended"));});
    await click("Approve voice take");
    expect(find("Generate Video")).toBeUndefined();
    await click("Select for movie");
    expect(find("Generate Video")?.disabled).toBe(false);
    expect(state.video).not.toHaveBeenCalled();
    await click("Generate Video",true);
    expect(state.video).toHaveBeenCalledExactlyOnceWith({confirm:false,confirmNoSpeech:false});
    expect(host.textContent).toContain("$1.04");
    await click("Cancel");
    expect(find("Confirm paid render")).toBeUndefined();
    expect(find("Generate Video")?.disabled).toBe(false);
    await click("Generate Video");
    await click("Confirm paid render",true);
    expect(state.video).toHaveBeenCalledTimes(3);
    expect(state.video).toHaveBeenLastCalledWith(expect.objectContaining({confirm:true,fingerprint:"video-price"}));
    expect(request).toHaveBeenCalledTimes(5);
    expect(host.textContent).toContain("movie.state.queued");
    expect(host.querySelector("form")).toBe(form);
    expect(host.querySelector("#movie-new-brief")).toBe(title);
    expect(api.createMovieProject).toHaveBeenCalledTimes(1);
    expect(state.push).not.toHaveBeenCalled();
  } finally {
    await act(async()=>root.unmount());
    host.remove();
    HTMLElement.prototype.scrollIntoView=original;
    vi.restoreAllMocks();
  }
});
