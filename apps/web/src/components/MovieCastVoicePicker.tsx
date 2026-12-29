"use client";
import { SupportLink } from "./SupportLink";

import { useEffect, useRef, useState } from "react";
import speech from "./MovieSpeech.module.css";
import { Play, Square } from "lucide-react";
import { api, type MovieCastVoiceCatalog } from "@/lib/api";
import { API_URL } from "@/lib/apiBase";
import { prepareVoiceRecording } from "@/lib/movieVoiceRecording";
import { isScriptedVoice } from "@/lib/dialoguePlan";
import { movieDialogueLabel } from "@/lib/movieDialogueLabels";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import { savedVoiceLabel } from "./movieSoundLabels";

function useVoiceLabels() {
  const { locale, languagePackId } = useLocale();
  return (key: Parameters<typeof movieDialogueLabel>[1]) => movieDialogueLabel(languagePackId === "zh-CN" ? "zh-CN" : locale, key);
}

function VoicePreview({ url, name, personal }: { url: string; name: string; personal: boolean }) {
  const label = useVoiceLabels();
  const audio = useRef<HTMLAudioElement>(null);
  const [playing, setPlaying] = useState(false);
  const [failed, setFailed] = useState(false);
  useEffect(() => {
    const player = audio.current;
    return () => { player?.pause(); };
  }, []);
  async function toggle() {
    const player = audio.current;
    if (!player) return;
    if (!player.paused) { player.pause(); player.currentTime = 0; return; }
    if (failed || player.error) player.load();
    setFailed(false);
    try { await player.play(); }
    catch (error) {
      if (error instanceof Error && error.name === "AbortError") return;
      setPlaying(false);
      setFailed(true);
    }
  }
  return <><audio ref={audio} src={url} preload="none" crossOrigin={personal ? "use-credentials" : undefined}
    onPlay={() => setPlaying(true)} onPause={() => setPlaying(false)} onEnded={() => setPlaying(false)}
    onError={() => { setPlaying(false); setFailed(true); }} /><button type="button" className="movie-workspace-button" onClick={() => void toggle()}
    aria-label={(playing ? label("stopSample") : label("playSample")) + " · " + name}>
    {playing ? <Square size={14} /> : <Play size={14} />}{playing ? label("stopSample") : label("playSample")}</button>
    {failed && <small role="alert">{label("sampleFailed")} <SupportLink topic="Movie Studio" /></small>}</>;
}

export function MovieCastVoicePicker({ movieId, value, onChange, language = "", dialect = "", onSpeech, elevenOnly: scriptedOnly = false, sharedCatalog }: {
  movieId: string; value: string; onChange: (value: string) => void;
  sharedCatalog?: MovieCastVoiceCatalog | null;
  elevenOnly?: boolean; language?: string; dialect?: string; onSpeech?: (language: string, dialect: string) => void;
}) {
  const { locale, languagePackId } = useLocale();
  const t = inLanguage(languagePackId ?? locale);
  const searchLabel = languagePackId === "zh-CN" ? "搜索语言" : locale === "ar" ? "ابحث عن لغة" : locale === "ku" ? "گەڕان بەدوای زمان" : "Search languages";
  const [query, setQuery] = useState("");
  const [voiceQuery, setVoiceQuery] = useState("");
  const [gender, setGender] = useState("all");
  const label = useVoiceLabels();
  const [localCatalog, setCatalog] = useState<MovieCastVoiceCatalog>();
  const catalog = sharedCatalog ?? localCatalog;
  const [failed, setFailed] = useState(false);
  const [revision, setRevision] = useState(0);
  const [adding, setAdding] = useState(false);
  const pending = catalog?.privateVoices?.some(v => v.status === "processing");
  useEffect(() => {
    if (sharedCatalog !== undefined) return;
    let live = true;
    const refresh = () => api.getMovieCastVoices().then(c => { if (live) { setCatalog(c); setFailed(false); } })
      .catch(() => { if (live) setFailed(true); });
    void refresh();
    const timer = pending ? window.setInterval(refresh, 5000) : undefined;
    return () => { live = false; clearInterval(timer); };
  }, [movieId, revision, pending, sharedCatalog]);
  const personal = catalog?.privateVoices?.find(v => v.id === value);
  const preset = catalog?.voices.find(v => v.id === value);
  const genders = {
    all: t("All", "الكل", "هەموو", "全部"),
    female: t("Female", "أنثى", "مێ", "女声"),
    male: t("Male", "ذكر", "نێر", "男声"),
  };
  const voiceSearch = t("Search by name or style", "ابحث بالاسم أو الأسلوب", "گەڕان بە ناو یان شێواز", "搜索名称或风格");
  const filterLabel = t("Filter voices", "تصفية الأصوات", "پاڵاوتنی دەنگەکان", "筛选声音");
  const term = voiceQuery.trim().toLowerCase();
  type Choice = { label: string; gender?: string | null };
  const voiceLabel = (v: Choice) => {
    if (v.gender !== "female" && v.gender !== "male") return v.label;
    const [name, ...style] = v.label.split(" · ");
    return [name, genders[v.gender], ...style].join(" · ");
  };
  const matches = (v: Choice) => (gender === "all" || v.gender === gender) && v.label.toLowerCase().includes(term);
  const recommended = catalog && (catalog.scripted ?? catalog.eleven) ? catalog.voices.filter(v => isScriptedVoice(v.id)) : [];
  const filtered = recommended.filter(matches);
  const stock = scriptedOnly ? [] : catalog?.voices.filter(v => !isScriptedVoice(v.id) && matches(v)) ?? [];
  const personalChoices = scriptedOnly ? [] : catalog?.privateVoices?.filter(matches) ?? [];
  const current = personal ?? preset;
  const accents = catalog?.dialects?.[language] ?? [];
  const codes = catalog?.languages.filter(code => code === language ||
    (code + " " + catalog.languageNames?.[code]).toLowerCase().includes(query.trim().toLowerCase())) ?? [];
  const scripted = isScriptedVoice(value);
  const incompatible = value && language && !scripted && catalog?.legacyLanguages && !catalog.legacyLanguages.includes(language);
  const url = scripted && preset ? API_URL + "/api/movie-studio/dialogue/samples/" + encodeURIComponent(value) : personal ? API_URL + "/api/movie-studio/private-voices/" + encodeURIComponent(personal.id.slice(8)) + "/sample"
    : preset?.id.startsWith("runway:v4:") ? "https://d3phaj0sisr2ct.cloudfront.net/app/magic-tools/text-to-speech-voice-samples/" + encodeURIComponent(preset.id.slice(10)) + ".mp3" : null;
  return <div className="movie-cast-field is-wide">
    {onSpeech && <div className={speech.fields}>
      <label>{label("language")}
        <input type="search" placeholder={searchLabel} value={query}
          onChange={e => setQuery(e.target.value)} aria-label={searchLabel} />
        <select aria-label={label("language")} disabled={!catalog} value={language}
          onChange={e => { setQuery(""); onSpeech(e.target.value, ""); }}>
          {!scriptedOnly && <option value="">Use movie language</option>}
          {language && !codes.includes(language) && <option value={language} disabled>{language} · unavailable</option>}
          {codes.map(code => <option key={code} value={code}>{catalog?.languageNames?.[code] ?? code}</option>)}
        </select>
      </label>
      <label>{locale === "ar" ? "اللهجة" : locale === "ku" ? "شێوەزار" : "Dialect / accent"}
        <select value={dialect} disabled={!language || !accents.length} onChange={e => onSpeech(language, e.target.value)}>
          <option value="">Auto · follow the script</option>
          {dialect && !accents.includes(dialect) && <option disabled value={dialect}>{dialect} · unavailable</option>}
          {accents.map(accent => <option key={accent}>{accent}</option>)}
        </select>
        <small>{dialect ? "Accent direction is approximate. Check pronunciation in the preview." :
          "Leave on Auto to preserve the delivery of the written dialogue."}</small>
      </label>
    </div>}
    {!!recommended.length && <div className={speech.voiceFilters} role="group" aria-label={filterLabel}>
      <input type="search" value={voiceQuery} placeholder={voiceSearch} aria-label={voiceSearch}
        onChange={e => setVoiceQuery(e.target.value)} />
      <div className={speech.genderButtons}>
        {Object.entries(genders).map(([key, title]) =>
          <button type="button" key={key} aria-pressed={gender === key} onClick={() => setGender(key)}>{title}</button>)}
      </div>
      {!filtered.length && !stock.length && !personalChoices.length && <small role="status">
        {t("No matching voices. Clear the search or change the filter.", "لا توجد أصوات مطابقة. امسح البحث أو غيّر الفلتر.",
          "هیچ دەنگێک نەدۆزرایەوە. گەڕان بسڕەوە یان پاڵێوەر بگۆڕە.", "没有匹配的声音。请清空搜索或调整筛选条件。")}
      </small>}
    </div>}
    <div className="movie-cast-voices"><label>{label("castVoice")}
    <select aria-label={label("castVoice")} value={value} onChange={e => onChange(e.target.value)} disabled={!catalog}>
      <option value="">{label("pick")}</option>
      {value && !personal && !preset && <option value={value}>{value.startsWith("private:") ? label("privateVoice") : savedVoiceLabel(languagePackId ?? locale)}</option>}
      {current && !matches(current) && <option hidden value={value}>{voiceLabel(current)}</option>}
      {!!filtered.length && <optgroup label={t("Recommended for recurring characters", "موصى بها للشخصيات المتكررة", "پێشنیارکراو بۆ کەسایەتییە دووبارەکان", "推荐用于多次出场的角色")}>{filtered.map(v => <option key={v.id} value={v.id}>{voiceLabel(v)}</option>)}</optgroup>}
      {!!stock.length && <optgroup label={label("stockVoices")}>{stock.map(v => <option key={v.id} value={v.id}>{voiceLabel(v)}</option>)}</optgroup>}
      {!!personalChoices.length && <optgroup label={label("myVoices")}>{personalChoices.map(v =>
        <option key={v.id} value={v.id} disabled={v.status !== "ready"}>{v.label}{v.status !== "ready" ? " · " + label(v.status === "failed" ? "voiceFailed" : "processingVoice") : ""}</option>)}</optgroup>}
    </select></label>
    {url && <VoicePreview key={url} url={url} name={personal?.label ?? voiceLabel(preset!)} personal={!!personal || scripted} />}
    <small>{failed ? label("catalogDown") : scriptedOnly ? (catalog && !recommended.length ? t(
      "Character voices are currently unavailable. Choose another sound option.",
      "أصوات الشخصيات غير متاحة حالياً. اختر خيار صوت آخر.",
      "دەنگی کەسایەتییەکان لە ئێستادا بەردەست نییە. بژاردەیەکی تری دەنگ هەڵبژێرە.",
      "暂时无法使用角色配音。请选择其他配声方式。"
    ) : null) : incompatible ? t(
      "Choose a recommended voice for this language.", "اختر صوتاً موصى به لهذه اللغة.",
      "دەنگێکی پێشنیارکراو بۆ ئەم زمانە هەڵبژێرە.", "请为此语言选择推荐的声音。"
    ) :
      scripted ? "This voice follows the character across scenes. Preview and approve each line in Production → Dialogue & voice. Changing the voice requires new approval." : label("castHelp")}</small>
    {!scriptedOnly && catalog?.canCreatePrivateVoice && <button type="button" className="movie-workspace-button is-secondary" aria-expanded={adding}
      onClick={() => setAdding(!adding)}>{label("addVoice")}</button>}
    {adding && <Enrollment movieId={movieId} onDone={() => { setRevision(n => n + 1); setAdding(false); }} />}
    {pending && <small role="status">{label("processingHint")}</small>}</div>
  </div>;
}

function Enrollment({ movieId, onDone }: { movieId: string; onDone: () => void }) {
  const label = useVoiceLabels();
  const [name, setName] = useState("");
  const [consent, setConsent] = useState(false);
  const [sample, setSample] = useState<Blob>();
  const samplePlayer = useRef<HTMLAudioElement>(null);
  const [busy, setBusy] = useState(false);
  const [recording, setRecording] = useState(false);
  const [error, setError] = useState("");
  const [maximum, setMaximum] = useState<number>();
  const requestId = useRef("");
  const source = useRef<MediaRecorder | null>(null);
  const live = useRef(false);
  const stopTimer = useRef<number | undefined>(undefined);
  useEffect(() => {
    live.current = true;
    return () => {
      live.current = false;
      clearTimeout(stopTimer.current);
      const recorder = source.current;
      if (recorder && recorder.state !== "inactive") recorder.stop();
      recorder?.stream.getTracks().forEach(t => t.stop());
    };
  }, []);
  useEffect(() => {
    const player = samplePlayer.current;
    if (!sample || !player) return;
    const url = URL.createObjectURL(sample);
    player.src = url;
    return () => URL.revokeObjectURL(url);
  }, [sample]);
  async function prepare(file: Blob) {
    setError(""); setMaximum(undefined); setSample(undefined); setBusy(true); requestId.current = "";
    try { const wav = await prepareVoiceRecording(file); if (live.current) setSample(wav); }
    catch { if (live.current) setError(label("invalidRecording")); }
    finally { if (live.current) setBusy(false); }
  }
  async function record() {
    setError(""); setBusy(true);
    let stream: MediaStream | undefined;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      if (!live.current) { stream.getTracks().forEach(t => t.stop()); return; }
      const recorder = new MediaRecorder(stream);
      source.current = recorder;
      const parts: Blob[] = [];
      recorder.ondataavailable = e => { if (e.data.size) parts.push(e.data); };
      recorder.onstop = () => {
        clearTimeout(stopTimer.current);
        recorder.stream.getTracks().forEach(t => t.stop()); source.current = null;
        if (live.current) { setRecording(false); void prepare(new Blob(parts, { type: recorder.mimeType })); }
      };
      recorder.start(); setRecording(true); setSample(undefined); setMaximum(undefined);
      stopTimer.current = window.setTimeout(() => { if (recorder.state === "recording") recorder.stop(); }, 89000);
    } catch { stream?.getTracks().forEach(t => t.stop()); if (live.current) setError(label("microphoneError")); }
    finally { if (live.current) setBusy(false); }
  }
  async function submit() {
    if (busy || !sample || !consent || !name.trim()) return;
    setBusy(true); setError("");
    try {
      if (maximum === undefined) {
        const quote = await api.quoteMoviePrivateVoice(movieId); setMaximum(quote.maximumUsd);
      } else {
        requestId.current ||= crypto.randomUUID();
        await api.createMoviePrivateVoice(movieId, requestId.current, name.trim(), maximum, sample);
        if (live.current) onDone();
      }
    } catch (e) { setMaximum(undefined); setError(e instanceof Error ? e.message : label("failed")); }
    finally { if (live.current) setBusy(false); }
  }
  return <fieldset className="movie-voice-enrollment"><legend>{label("addVoice")}</legend>
    <label>{label("voiceName")}<input maxLength={100} value={name} disabled={busy} onChange={e => { setName(e.target.value); requestId.current = ""; setMaximum(undefined); }} /></label>
    <small>{label("recordingHelp")}</small><label>{label("uploadVoice")}<input type="file" accept="audio/*,.mp3,.wav,.m4a,.webm" disabled={recording || busy}
      onChange={e => { const f = e.target.files?.[0]; if (f) void prepare(f); }} /></label>
    <button type="button" className="movie-workspace-button is-secondary" disabled={busy}
      onClick={() => recording ? source.current?.stop() : void record()}>{label(recording ? "stopRecording" : "recordVoice")}</button>
    {recording && <span role="status">{label("recording")}</span>}
    {sample && <audio controls ref={samplePlayer} aria-label={label("yourSample")} />}
    <label><input type="checkbox" checked={consent} disabled={busy} onChange={e => { setConsent(e.target.checked); setMaximum(undefined); }} />{label("voiceConsent")}</label>
    <button type="button" className="movie-workspace-button is-primary" disabled={busy || recording || !name.trim() || !sample || !consent}
      onClick={() => void submit()}>{maximum === undefined ? label("voicePrice") : label("confirmVoice") + " · " + new Intl.NumberFormat(undefined, { style: "currency", currency: "USD", maximumFractionDigits: 4 }).format(maximum)}</button>
    {error && <span role="alert">{error}</span>}
  </fieldset>;
}
