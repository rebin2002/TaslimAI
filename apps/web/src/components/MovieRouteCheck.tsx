"use client";

import { sceneLabels } from "./MovieSceneRules";
import { useState } from "react";
import { api, type ProviderRule } from "@/lib/api";
import { names, resolutions, usd } from "@/lib/movieOutput";
import s from "./MovieEntry.module.css";

export function MovieRouteCheck({rule,valid}:{rule:ProviderRule;valid:boolean}) {
  const [scene,setScene]=useState("");
  const [seconds,setSeconds]=useState(10);
  const [ratio,setRatio]=useState("16:9");
  const [resolution,setResolution]=useState("720p");
  const [pending,setPending]=useState(false);
  const [response,setResponse]=useState<{key:string;data?:Awaited<ReturnType<typeof api.checkMovieRoute>>}>();
  const key=JSON.stringify([rule,seconds,ratio,resolution,scene]);
  const result=response?.key===key?response:undefined;
  async function check(){
    setPending(true);
    try {setResponse({key,data:scene ? await api.checkMovieRoute(rule,seconds,ratio,resolution,scene) : await api.checkMovieRoute(rule,seconds,ratio,resolution)});}
    catch {setResponse({key});}
    finally {setPending(false);}
  }
  return <section className={s.panel}>
    <strong>Check video routing</strong>
    <small>Test the draft rule for one clip. No render, charge or settings change. Final eligibility is checked again at checkout.</small>
    <div className={s.pair}>
      <label>Scene to check<select value={scene} onChange={e=>setScene(e.target.value)}>
        <option value="">Tier priorities alone</option>
        {Object.entries(sceneLabels).map(([id,label])=><option value={id} key={id}>{label}</option>)}
      </select></label>
      <label>Test duration (seconds)
        <input type="number" value={Number.isFinite(seconds)?seconds:""}
          onKeyDown={event=>{if(event.key==="Enter")event.preventDefault();}} onChange={e=>setSeconds(e.target.valueAsNumber)}/>
      </label>
      <label>Test format<select value={ratio} onChange={e=>setRatio(e.target.value)}>
        <option>16:9</option><option>9:16</option>
      </select></label>
      <label>Test resolution<select value={resolution} onChange={e=>setResolution(e.target.value)}>
        {resolutions.map(r=><option value={r} key={r}>{r==="2160p"?"4K":r}</option>)}
      </select></label>
      <button type="button" onClick={()=>void check()} disabled={pending||!valid||!Number.isInteger(seconds)||seconds<4||seconds>30}>
        {pending?"Checking…":"Check draft routes"}
      </button>
    </div>
    {!valid && <small>Set valid spending limits, model assignments and priorities first.</small>}
    <div role="status">
      {result && !result.data && "Unable to check these settings. Review the rule and try again."}
      {result?.data?.paused && "All activities are paused."}
      {result?.data?.results?.map(row=><div key={row.quality} className={s.line}>
        <div className={s.row}><strong>{names[row.quality as keyof typeof names]}</strong>
          <span>{row.model??"No eligible model"}</span></div>
        {row.cost!=null && row.maximum!=null && <small>Provider estimate {usd(row.cost)} · Customer maximum {usd(row.maximum)}</small>}
      </div>)}
    </div>
  </section>;
}
