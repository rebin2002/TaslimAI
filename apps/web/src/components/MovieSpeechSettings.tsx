"use client";

import { useState } from "react";
import { Languages } from "lucide-react";
import { api, type OwnerSpeech, type SpeechPolicy } from "@/lib/api";
import style from "./MovieSpeech.module.css";
import panel from "./ProviderRoutingPanel.module.css";

type ListKey = Exclude<keyof SpeechPolicy, "elevenEnabled">;
export function MovieSpeechSettings() {
  const [data, setData] = useState<OwnerSpeech>();
  const [draft, setDraft] = useState<SpeechPolicy>();
  const [search, setSearch] = useState("");
  const [code, setCode] = useState("ar");
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState("");
  async function load(save = false) {
    if (busy) return;
    setBusy(true); setNotice("");
    try {
      const result = save && data && draft ? await api.saveOwnerSpeech(data.revision, draft) : await api.ownerSpeech();
      setData(result); setDraft(undefined); setNotice(save ? "Saved for Movie Studio." : "");
    } catch { setNotice("Could not load or save these settings. Refresh to check for newer changes."); }
    finally { setBusy(false); }
  }
  const policy = draft ?? data?.settings;
  function toggle(key: ListKey, value: string) {
    if (!policy) return;
    const list = policy[key];
    setNotice(""); setDraft({ ...policy, [key]: list.includes(value) ? list.filter(v => v !== value) : [...list, value] });
  }
  const options = Object.entries(data?.languages ?? {}).filter(([id,name]) => (id+" "+name).toLowerCase().includes(search.trim().toLowerCase()));
  const selected = options.some(([id]) => id === code) ? code : options[0]?.[0];
  return <details lang="en" dir="ltr" className={panel.panel} onToggle={e => { if (e.currentTarget.open && !data) void load(); }}>
    <summary><Languages size={20} aria-hidden /> Movie languages &amp; voices
      <span>{data && policy ? Object.keys(data.languages).length - policy.disabledLanguages.length + " languages enabled" : "Movie Studio"}</span>
    </summary>
    <div className={panel.body}>
      {data && policy && <>
        <strong>Dialogue approval</strong>
        <p>Directors approve recorded lines before rendering. Saving a character voice keeps it consistent across scenes and disables native speech for the whole movie. For movies without assigned voices, you can allow script-only approval per language.</p>
        <div className={style.options}>
          <label><input type="checkbox" disabled={busy} checked={policy.elevenEnabled}
            onChange={e => { setDraft({ ...policy, elevenEnabled:e.target.checked }); setNotice(""); }} />
            ElevenLabs v4 · {data.configured ? "Configured" : "Unavailable"}</label>
        </div>
        <div className={style.fields}>
          <label>Find a language<input type="search" value={search} placeholder="Language or code" onChange={e => setSearch(e.target.value)} /></label>
          <label>Language<select value={selected ?? ""} onChange={e => setCode(e.target.value)}>
            {!options.length && <option value="">No matches</option>}
            {options.map(([id,name]) => <option key={id} value={id}>{name}{policy.disabledLanguages.includes(id) ? " · off" : ""}</option>)}
          </select></label>
        </div>
        {selected && <div className={style.review}>
          <strong>{data.languages[selected]}</strong>
          <div className={style.options}>
            <label><input type="checkbox" disabled={busy} checked={!policy.disabledLanguages.includes(selected)}
              onChange={() => toggle("disabledLanguages",selected)} />Available to directors</label>
            <label><input type="checkbox" disabled={busy || policy.disabledLanguages.includes(selected)} checked={policy.nativeLanguages.includes(selected)}
              onChange={() => toggle("nativeLanguages",selected)} />Allow native speech with script approval in movies without assigned voices</label>
          </div>
          <p>Dialect directions are approximate. Auto follows the script and voice.</p>
          <div className={style.options}>{data.dialects[selected]?.map(d => <label key={d}>
            <input type="checkbox" disabled={busy || policy.disabledLanguages.includes(selected)} checked={!policy.disabledDialects.includes(selected+":"+d)}
              onChange={() => toggle("disabledDialects",selected+":"+d)} />{d}</label>) ?? <small>Auto only</small>}</div>
        </div>}
        <details><summary>Voice catalog</summary>
          <div className={style.options}>{data.voices.map(v => <label key={v.id}>
            <input type="checkbox" disabled={busy} checked={!policy.disabledVoices.includes(v.id)}
              onChange={() => toggle("disabledVoices",v.id)} />{v.label} · {v.provider}</label>)}</div>
        </details>
      </>}
      <div className={style.actions}>
        <button type="button" disabled={!draft || busy} onClick={() => void load(true)}>Save movie settings</button>
        <button type="button" disabled={busy} onClick={() => void load()}>{draft ? "Discard and refresh" : "Refresh"}</button>
        <span role="status">{busy ? "Working…" : notice}</span>
      </div>
    </div>
  </details>;
}
