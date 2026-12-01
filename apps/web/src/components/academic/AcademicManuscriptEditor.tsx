"use client";

import { useEffect, useId, useImperativeHandle, useMemo, useRef, useState, type Ref } from "react";
import { BookOpen, Check, Download, FileText, List, Pencil, Quote, Save } from "lucide-react";
import { ApiError } from "@/lib/api";
import { AcademicExportApiError, downloadFile, type AcademicExportFormat } from "@/lib/academicExportApi";
import { manuscriptApi, type Manuscript, type ManuscriptSource } from "@/lib/academicManuscriptApi";
import { ManuscriptTemplatePicker } from "./ManuscriptTemplatePicker";
import { AcademicPassageComposer } from "./AcademicPassageComposer";
import { manuscriptCopy } from "./academicManuscriptCopy";
import { displayManuscriptText, manuscriptWords, storedManuscriptText } from "./academicManuscriptText";
import styles from "./AcademicManuscriptEditor.module.css";

export type ManuscriptDraftReader = () => { heading: string; text: string }[];
type EditorProps = {
  draftReader?: Ref<ManuscriptDraftReader>;
  projectId: string;
  language: string;
  view?: "chapters" | "export";
  onDirtyChange?: (dirty: boolean) => void;
  onRevisionChange?: (revision: number) => void;
};
type ChapterEdit = { display: string; original: string; sources: ManuscriptSource[] };

export function AcademicManuscriptEditor(props: EditorProps) {
  return <ManuscriptWorkspace key={props.projectId} {...props}/>;
}

function ManuscriptWorkspace({projectId, language, view = "chapters", onDirtyChange, onRevisionChange, draftReader}: EditorProps) {
  const c = manuscriptCopy(language);
  const fmt = useMemo(() => new Intl.NumberFormat(language), [language]);
  const [doc, setDoc] = useState<Manuscript>();
  const [loadAttempt, setLoadAttempt] = useState(0);
  const [loadError, setLoadError] = useState("");
  const [edits, setEdits] = useState<Record<string, ChapterEdit>>({});
  const [activeId, setActiveId] = useState("");
  const [targetInput, setTargetInput] = useState<string | null>(null);
  const [citationsOpen, setCitationsOpen] = useState(false);
  const [sourceId, setSourceId] = useState("");
  const [configurationId, setConfigurationId] = useState<string>();
  const [disclosure, setDisclosure] = useState("");
  const [working, setWorking] = useState("");
  const [generating, setGenerating] = useState(false);
  const [error, setError] = useState("");
  const [message, setMessage] = useState("");
  const mounted = useRef(false);
  const locked = useRef(false);
  const editor = useRef<HTMLTextAreaElement>(null);
  const chapterNav = useRef<HTMLElement>(null);
  const dirtyCallback = useRef(onDirtyChange);
  const revisionCallback = useRef(onRevisionChange);
  const targetId = useId();
  const disclosureHintId = useId();
  const active = doc?.chapters.find(ch => ch.id === activeId) ?? doc?.chapters[0];
  const activeEdit = active ? edits[active.id] : undefined;
  const sourceList = activeEdit?.sources ?? doc?.sources ?? [];
  const display = activeEdit?.display ?? displayManuscriptText(active?.text ?? "", sourceList);
  const conflict = !!activeEdit && activeEdit.original !== active?.text;
  const targetDirty = targetInput !== null && targetInput !== String(doc?.targetWords);
  const dirty = !!Object.keys(edits).length || targetDirty;
  useImperativeHandle(draftReader, () => () => {
    const passages = (doc?.chapters ?? []).filter(ch => edits[ch.id])
      .map(ch => ({heading: ch.heading, text: edits[ch.id].display}));
    if (targetDirty && targetInput !== null) passages.push({heading: c.target, text: targetInput});
    if (disclosure.trim()) passages.push({heading: c.disclosure, text: disclosure});
    return passages;
  }, [doc, edits, targetDirty, targetInput, disclosure, c.target, c.disclosure]);
  const busy = !!working || generating;
  const counts = useMemo(() => new Map(doc?.chapters.map(ch => {
    const local = edits[ch.id];
    return [ch.id, local ? manuscriptWords(storedManuscriptText(local.display, local.sources)) : ch.wordCount];
  })), [doc, edits]);
  const total = [...counts.values()].reduce((sum, n) => sum + n, 0);

  useEffect(() => { revisionCallback.current = onRevisionChange; }, [onRevisionChange]);
  useEffect(() => { if (doc) revisionCallback.current?.(doc.revision); }, [doc]);
  useEffect(() => { dirtyCallback.current = onDirtyChange; }, [onDirtyChange]);
  useEffect(() => { dirtyCallback.current?.(dirty || generating); }, [dirty, generating]);
  useEffect(() => () => { dirtyCallback.current?.(false); }, []);
  useEffect(() => {
    if (!dirty && !generating) return;
    const guard = (event: BeforeUnloadEvent) => { event.preventDefault(); event.returnValue = ""; };
    window.addEventListener("beforeunload", guard);
    return () => window.removeEventListener("beforeunload", guard);
  }, [dirty, generating]);
  useEffect(() => {
    mounted.current = true;
    const controller = new AbortController();
    manuscriptApi.get(projectId, controller.signal).then(data => {
      if (!controller.signal.aborted && data.projectId === projectId) {
        setDoc(data); setLoadError("");
      }
    }).catch((err: unknown) => {
      if (!controller.signal.aborted) setLoadError(err instanceof ApiError && [403, 404].includes(err.status) ? c.forbidden : c.loadError);
    });
    return () => { mounted.current = false; controller.abort(); };
  }, [projectId, loadAttempt, c.forbidden, c.loadError]);

  useEffect(() => {
    const nav = chapterNav.current;
    if (!nav || view !== "chapters") return;
    const revealActiveChapter = () => {
      if (nav.scrollWidth <= nav.clientWidth) return;
      const button = nav.querySelector<HTMLElement>('[aria-current="step"]');
      if (!button) return;
      const item = button.getBoundingClientRect();
      const viewport = nav.getBoundingClientRect();
      if (item.left < viewport.left || item.right > viewport.right) {
        // Move just the horizontal outline. The student's reading position stays put.
        nav.scrollBy({ left: (item.left + item.right - viewport.left - viewport.right) / 2, behavior: "instant" });
      }
    };
    revealActiveChapter();
    const observer = typeof ResizeObserver !== "undefined" ? new ResizeObserver(revealActiveChapter) : null;
    observer?.observe(nav);
    window.addEventListener("resize", revealActiveChapter);
    return () => { observer?.disconnect(); window.removeEventListener("resize", revealActiveChapter); };
  }, [active?.id, view]);

  async function refresh() {
    try {
      const latest = await manuscriptApi.get(projectId);
      if (mounted.current && latest.projectId === projectId) setDoc(latest);
    } catch {
      if (mounted.current) setError(c.loadError);
    }
  }

  function change(value: string) {
    if (!doc || !active) return;
    const id = active.id;
    setEdits(all => {
      const previous = all[id] ?? {original: active.text, sources: doc.sources};
      const next = {...all};
      if (value === displayManuscriptText(active.text, previous.sources)) delete next[id];
      else next[id] = {...previous, display: value};
      return next;
    });
    setMessage("");
  }

  async function run(action: string, work: () => Promise<void>) {
    if (locked.current || generating) return;
    locked.current = true;
    setWorking(action); setError(""); setMessage("");
    try { await work(); }
    catch (err) {
      if (!mounted.current) return;
      const e = err instanceof ApiError || err instanceof AcademicExportApiError ? err : null;
      if (/disclos/i.test(e?.code ?? "")) setError(c.requiredDisclosure);
      else if (/cit(e|ation)|source/i.test(e?.code ?? "")) setError(c.sourceChanged);
      else if (e?.code === "ACADEMIC_MANUSCRIPT_EMPTY") setError(c.emptyExport);
      else if (e?.code === "ACADEMIC_MANUSCRIPT_CONFLICT" || (e?.status === 409 && !e.code)) {
        setError(action === "download" ? c.downloadStale : c.conflict);
        await refresh();
      } else if (e instanceof AcademicExportApiError && [400,404,409,429].includes(e.status) && e.message && e.code !== "PROJECT_NOT_FOUND") setError(e.message);
      else if (e && [401,403,404].includes(e.status)) setError(c.forbidden);
      else if (e?.status === 400 && e.message) setError(e.message);
      else setError(action === "download" ? c.exportError : c.saveError);
    } finally {
      locked.current = false;
      if (mounted.current) setWorking("");
    }
  }

  function save() {
    if (!doc || !active || !activeEdit || conflict) return;
    void run("save", async () => {
      const saved = await manuscriptApi.save(projectId, active.id, doc.revision, storedManuscriptText(activeEdit.display, activeEdit.sources));
      if (!mounted.current) return;
      setDoc(saved);
      setEdits(all => { const next = {...all}; delete next[active.id]; return next; });
      setMessage(c.saved);
    });
  }

  function saveTarget() {
    if (!doc || targetInput === null) return;
    const value = Number(targetInput);
    if (!Number.isSafeInteger(value) || value < 1 || value > 100000) { setError(c.targetError); return; }
    void run("target", async () => {
      const saved = await manuscriptApi.target(projectId, doc.revision, value);
      if (mounted.current) { setDoc(saved); setTargetInput(null); setMessage(c.saved); }
    });
  }

  function download(format: AcademicExportFormat) {
    if (!doc || dirty || !doc.wordCount) return;
    void run("download", async () => {
      const file = await manuscriptApi.download(projectId, doc.revision, format, disclosure.trim() || undefined, configurationId);
      if (mounted.current) { downloadFile(file.blob, file.fileName); setMessage(c.exported); }
    });
  }

  function insertCitation() {
    const index = sourceList.findIndex(s => s.id === sourceId);
    if (index < 0 || !editor.current) return;
    const {selectionStart, selectionEnd} = editor.current;
    const marker = `⟦${index + 1}⟧`;
    change(display.slice(0, selectionStart) + marker + display.slice(selectionEnd));
    setCitationsOpen(false);
    requestAnimationFrame(() => {
      editor.current?.focus();
      editor.current?.setSelectionRange(selectionStart + marker.length, selectionStart + marker.length);
    });
  }

  if (!doc || !active) return <div className={styles.load} aria-live="polite">
    {loadError || c.loading}
    {loadError && <button className={styles.secondary} type="button" onClick={() => setLoadAttempt(n => n + 1)}>{c.retry}</button>}
  </div>;
  return <section className={styles.workspace} aria-label={c.manuscript}>
    <header className={styles.progressHeader}>
      <div className={styles.progressTop}><h3 className={styles.progressLabel}><BookOpen size={18} aria-hidden />{c.progress}</h3>
        <button type="button" className={styles.link} disabled={busy} aria-expanded={targetInput !== null}
          onClick={() => setTargetInput(targetInput === null ? String(doc.targetWords) : null)}><Pencil size={13} aria-hidden />{c.editTarget}</button></div>
      {targetInput !== null && <form className={styles.targetForm} onSubmit={e => { e.preventDefault(); saveTarget(); }}>
        <label htmlFor={targetId}>{c.target}</label><input id={targetId} type="number" step={1} min={1} max={100000} required
          disabled={busy} value={targetInput} onChange={e => setTargetInput(e.target.value)}/>
        <button type="submit" disabled={busy} className={styles.secondary}>{c.saveTarget}</button>
        <button type="button" disabled={busy} className={styles.link} onClick={() => setTargetInput(null)}>{c.cancel}</button>
      </form>}
      <div className={styles.wordSummary}><strong>{fmt.format(total)}</strong><span>{c.of} {fmt.format(doc.targetWords)} {c.words}</span></div>
      <div className={styles.track} role="progressbar" aria-label={c.progress} aria-valuemin={0}
        aria-valuemax={doc.targetWords} aria-valuenow={Math.min(total, doc.targetWords)}
        aria-valuetext={`${fmt.format(total)} ${c.of} ${fmt.format(doc.targetWords)} ${c.words}`}>
        <span style={{width: Math.min(100, total / doc.targetWords * 100) + "%"}} /></div>
    </header>
    {error && <div className={styles.problem} role="alert">{error}</div>}
    {view === "export" ? <div className={styles.exportPanel}>
      <h3>{c.exportTitle}</h3><p>{c.exportIntro}</p>
      <dl className={styles.metrics}><div><dt>{c.written}</dt><dd>{fmt.format(doc.chapters.filter(ch => ch.wordCount > 0).length)} / {fmt.format(doc.chapters.length)}</dd></div>
        <div><dt>{c.citationCount}</dt><dd>{fmt.format(doc.sources.length)}</dd></div></dl>
      <ManuscriptTemplatePicker language={language} configurationId={configurationId} onChange={setConfigurationId} disabled={busy} />
      <label className={styles.inputLabel}>{c.disclosure}<textarea aria-label={c.disclosure} value={disclosure} rows={2} maxLength={6000} aria-describedby={disclosureHintId}
        onChange={e => setDisclosure(e.target.value)} /></label>
      <p id={disclosureHintId} className={styles.feedback}>{c.disclosureHint}</p>
      <div className={styles.exportActions}>
        <button type="button" className={styles.primary} disabled={busy || dirty || !doc.wordCount} onClick={() => download("docx")}><Download size={16} aria-hidden />{c.exportWord}</button>
        <button type="button" className={styles.secondary} disabled={busy || dirty || !doc.wordCount} onClick={() => download("pdf")}><FileText size={16} aria-hidden />{c.exportPdf}</button></div>
      <p className={styles.feedback} role="status">{working === "download" ? c.exporting : dirty ? c.saveOther : !doc.wordCount ? c.emptyExport : message}</p>
    </div> : <div className={styles.writingLayout}>
      <nav ref={chapterNav} className={styles.chapters} aria-label={c.chapters}>
        <h3><List size={15} aria-hidden/>{c.outline}</h3>
        {doc.chapters.map((ch, i) => <button type="button" key={ch.id} aria-label={ch.heading}
          aria-current={active.id === ch.id ? "step" : undefined} disabled={busy}
          onClick={() => { setActiveId(ch.id); setSourceId(""); setCitationsOpen(false); setMessage(""); setError(""); }}>
          <span className={styles.ordinal}>{fmt.format(i + 1)}</span><span><strong>{ch.heading}</strong>
            <small>{fmt.format(counts.get(ch.id) ?? 0)} / {fmt.format(ch.targetWords)}{edits[ch.id] ? " · " + c.unsaved : ""}</small></span>
        </button>)}
      </nav>
      <div className={styles.chapter}>
        <div className={styles.chapterHeading}><div><span>{c.chapter} {fmt.format(doc.chapters.indexOf(active) + 1)}</span>
          <h3>{active.heading}</h3></div><small>{fmt.format(counts.get(active.id) ?? 0)} / {fmt.format(active.targetWords)} {c.words}</small></div>
        {conflict && <div className={styles.conflict} role="alert"><strong>{c.conflict}</strong>
          <details><summary>{c.compare}</summary><p dir="auto">{displayManuscriptText(active.text, doc.sources)}</p></details>
          <button type="button" className={styles.secondary} onClick={() => setEdits(all => ({...all,
            [active.id]: {...all[active.id], original:active.text}}))}>{c.keep}</button>
          <button type="button" className={styles.link} onClick={() => {
            if (window.confirm(c.discarded)) setEdits(all => { const next = {...all}; delete next[active.id]; return next; });
          }}>{c.useSaved}</button></div>}
        <textarea className={styles.paper} aria-label={c.text} dir="auto" ref={editor} value={display}
          placeholder={c.placeholder} readOnly={busy} maxLength={600000} onChange={e => change(e.target.value)}
          onKeyDown={e => { if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "s") { e.preventDefault(); save(); } }}/>
        <div className={styles.tools}><div className={styles.citations}>
          <button type="button" className={styles.tool} aria-expanded={citationsOpen} disabled={busy}
            onClick={() => setCitationsOpen(!citationsOpen)}><Quote size={15} aria-hidden />{c.addCitation}</button>
          {citationsOpen && <div className={styles.citationPicker}>
            {sourceList.length ? <><label>{c.source}<select aria-label={c.source} value={sourceId} onChange={e => setSourceId(e.target.value)}>
              <option value="">{c.sourcePlaceholder}</option>
              {sourceList.map((s,i) => <option key={s.id} value={s.id}>{fmt.format(i + 1)}. {s.title} {s.label}</option>)}
            </select></label><button type="button" className={styles.secondary} disabled={!sourceId || busy} onClick={insertCitation}>{c.insert}</button></> : <p>{c.noSources}</p>}
          </div>}
        </div>
        <AcademicPassageComposer key={active.id} projectId={projectId} chapterId={active.id} manuscript={doc} isDirty={!!activeEdit || targetDirty} onSaved={setDoc}
          language={language} text={storedManuscriptText(display, sourceList)} busy={!!working || conflict} onRefresh={refresh}
          formatText={text => displayManuscriptText(text, sourceList)} onGenerate={setGenerating}
          onAdd={text => change(display.trimEnd() + (display.trim() ? "\n\n" : "") + displayManuscriptText(text, sourceList))}/>
        </div>
        <footer className={styles.saveBar}><span className={styles.feedback} role="status">
          {activeEdit || working === "save" ? <i aria-hidden/> : <Check size={15} aria-hidden/>}
          {working === "save" ? c.saving : activeEdit ? c.unsaved : message || (active.wordCount ? c.saved : c.ready)}</span>
          <button type="button" className={styles.primary} disabled={busy || conflict || !activeEdit} onClick={save}>
            <Save size={15} aria-hidden />{c.save}</button></footer>
      </div>
    </div>}
  </section>;
}
