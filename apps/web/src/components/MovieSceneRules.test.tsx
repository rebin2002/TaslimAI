// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { it,expect,vi } from "vitest";
import type { ProviderRule } from "@/lib/api";
import { MovieSceneRules, sceneDraft } from "./MovieSceneRules";

it("drafts without saving, preserves limits and allows individual scene overrides", async()=>{
  const rule:ProviderRule={mode:"Default",pinned:null,maxRequestUsd:3,dayUsd:7,monthUsd:50,
    minQuality:60,minMarginPercent:0,minSuccessPercent:70,
    choices:["sand/magi-2","sd26/model","sd20mini/mini","sd26flash/flash","sandbatch/magi-2"].map(key=>({
      key,enabled:false,quality:90,priority:50,markupPercent:34}))};
  const draft=sceneDraft(rule,()=>true);
  expect(draft).toMatchObject({mode:"Smart",maxRequestUsd:3,dayUsd:7,monthUsd:50,movieVoiceSync:true,
    movieSceneModels:{dialogue:"sand/magi-2",action:"sd26/model"}});
  expect(draft.choices[0]).toMatchObject({enabled:true,markupPercent:34,moviePriorities:[0,100,70]});
  expect(draft.movieSceneModels?.general).toBeUndefined();
  expect(draft.choices[2].enabled).toBe(false);
  expect(draft.choices[3].moviePriorities).toEqual([90,90,0]);
  expect(draft.choices.at(-1)?.enabled).toBe(false);
  expect(rule.choices[0].enabled).toBe(false);
  const host=document.createElement("div"), root=createRoot(host), edit=vi.fn();
  const models=rule.choices.map(({key})=>({key,name:key,maximumSeconds:30,resolutions:["1080p"],priorities:[0,0,0]}));
  try {
    await act(async()=>root.render(<MovieSceneRules rule={draft} models={models} ready={()=>true} edit={edit}/>));
    const select=host.querySelector("select")!;
    expect(select.value).toBe("sand/magi-2");
    await act(async()=>{ select.value="sd26/model";select.dispatchEvent(new Event("change",{bubbles:true})); });
    expect(edit.mock.calls[0][0].movieSceneModels).toMatchObject({dialogue:"sd26/model",performance:"sand/magi-2"});
  } finally {await act(async()=>root.unmount());}
});
