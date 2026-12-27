"use client";

import type { ProviderRule, RoutingOverview } from "@/lib/api";
import styles from "./ProviderRoutingPanel.module.css";

export const sceneLabels: Record<string, string> = {
  dialogue: "Spoken dialogue", performance: "Close-ups & emotion", action: "Action & driving",
  landscape: "Scenery & aerial shots", product: "Products & commercials", general: "Other shots",
};

// A draft only. Keep the owner's budget, markup and thresholds. Never opt into batch processing.
const preset: Record<string, number[]> = {
  sd20mini: [90,0,0], sd20fast: [80,0,0], sd26flash: [70,65,0],
  sd20: [0,70,0], sd25flash: [0,90,0], sand: [0,80,70],
  sd25: [0,55,80], sd26: [0,50,90],
};

export function sceneDraft(rule:ProviderRule, ready:(key:string)=>boolean | undefined): ProviderRule {
  const choices=rule.choices.map(c=>{
    const priorities=preset[c.key.split("/")[0]];
    return priorities ? {...c,enabled:!!ready(c.key),moviePriorities:priorities} : c;
  });
  const preferred: Record<string,string> = {};
  for(const kind of Object.keys(sceneLabels)){
    const id = ["performance","dialogue"].includes(kind) ? "sand" : kind === "general" ? "sd25flash" : "sd26";
    const model=choices.find(c=>c.enabled && c.key.startsWith(id+"/"));
    if(model) preferred[kind]=model.key;
  }
  return {...rule,mode:"Smart", pinned:null,choices, movieSceneModels:preferred, movieVoiceSync:true};
}

export function MovieSceneRules({rule,models,edit,ready}:{
  rule:ProviderRule; models:NonNullable<RoutingOverview["movieModels"]>;
  edit:(next:Partial<ProviderRule>)=>void; ready:(key:string)=>boolean | undefined;
}){
  const preferences=rule.movieSceneModels;
  const on=preferences!=null;
  const active=!["Paused","Default"].includes(rule.mode);
  return <section>
    <strong>Scene-based selection</strong>
    <p>Quick Movie uses the brief and dialogue. Full Movie checks each shot. The preferred model runs first only when it is enabled for that tier, fits the requested output and passes all limits. Otherwise tier priorities apply. Manual mode always keeps its pin.</p>
    <button type="button" className="movie-workspace-button is-secondary" onClick={()=>edit(sceneDraft(rule,ready))}>
      Load recommended scene rules
    </button>
    <p>This draft switches to Smart, enables ready video models, resets tier priorities and enables MAGI-2 voice timing. Review your spending limits and save to apply.</p>
    {active && <>
      <label className={styles.check}><input type="checkbox" checked={on} onChange={e=>edit({movieSceneModels:e.target.checked?{}:null})}/>
        Prefer models by scene</label>
      {on && <div className={styles.grid}>{Object.entries(sceneLabels).map(([id,label])=>
        <label key={id}>{label}
          <select value={preferences[id]??""} onChange={e=>{
            const next={...preferences};
            if(e.target.value) next[id]=e.target.value;
            else delete next[id];
            edit({movieSceneModels:next});
          }}>
            <option value="">Use tier priorities</option>
            {models.map(m=>{
              const enabled=ready(m.key)&&rule.choices.some(c=>c.key===m.key&&c.enabled);
              return <option key={m.key} disabled={!enabled} value={m.key}>{m.name}{enabled?"":" · inactive"}</option>;
            })}
          </select>
        </label>)}</div>}
      <label className={styles.check}><input type="checkbox" checked={!!rule.movieVoiceSync} onChange={e=>edit({movieVoiceSync:e.target.checked})}/>
        MAGI-2 · Use approved dialogue for lip timing</label>
      <p>Only at 1080p. The approved recording guides the performance. Local timing adjustment requires one clearly visible face. The approved image guides appearance without forcing the first frame. Audio speed stays unchanged.</p>
    </>}
  </section>;
}
