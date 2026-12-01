"use client";

import { useEffect, useRef, useState } from "react";
import { Plus, Sparkles } from "lucide-react";
import { manuscriptApi, type Manuscript, type PassageSuggestion } from "@/lib/academicManuscriptApi";
import { ApiError } from "@/lib/api";
import { manuscriptCopy } from "./academicManuscriptCopy";
import { draftChapterToTarget } from "./draftChapterToTarget";
import styles from "./AcademicManuscriptEditor.module.css";

type Props = {
  projectId: string;
  chapterId: string;
  manuscript: Manuscript;
  isDirty: boolean;
  onSaved: (doc: Manuscript) => void;
  language: string;
  text: string;
  busy: boolean;
  formatText: (text: string) => string;
  onRefresh: () => Promise<void>;
  onGenerate: (pending: boolean) => void;
  onAdd: (text: string) => void;
};

export function AcademicPassageComposer({projectId, chapterId, manuscript, isDirty, onSaved, language, text, busy, formatText, onRefresh, onGenerate, onAdd}: Props) {
  const c = manuscriptCopy(language);
  const [expanded, setExpanded] = useState(false);
  const [focus, setFocus] = useState("");
  const [notes, setNotes] = useState("");
  const [pending, setPending] = useState<"preview" | "chapter" | null>(null);
  const [stopping, setStopping] = useState(false);
  const [message, setMessage] = useState("");
  const alive = useRef(false);
  const chapter = manuscript.chapters.find(ch => ch.id === chapterId);
  const [error, setError] = useState("");
  const [preview, setPreview] = useState<PassageSuggestion>();
  const support = preview?.paragraphs.flatMap(paragraph => paragraph.support ?? []) ?? [];
  const inFlight = useRef<AbortController | null>(null);
  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; inFlight.current?.abort(); };
  }, []);

  async function generate(mode: "preview" | "chapter") {
    if (busy || inFlight.current) return;
    const controller = new AbortController();
    inFlight.current = controller;
    setPending(mode);
    setStopping(false); setMessage("");
    onGenerate(true);
    setError("");
    setPreview(undefined);
    try {
      if (mode === "chapter") {
        const result = await draftChapterToTarget({manuscript, chapterId, focus, fieldworkNotes: notes,
          signal: controller.signal, onSaved: doc => { if (alive.current) onSaved(doc); }});
        if (alive.current) setMessage({target: c.reached, stopped: c.stopped, "no-progress": c.noProgress, limit: c.bounded}[result]);
        return;
      }
      const suggestion = await manuscriptApi.suggest(projectId, chapterId, {
        expectedRevision: manuscript.revision, focus: focus.trim(), fieldworkNotes: notes.trim(), currentText: text,
        requestId: crypto.randomUUID(),
      }, controller.signal);
      if (!controller.signal.aborted) setPreview(suggestion);
    } catch (err) {
      if (alive.current) {
        if (err instanceof ApiError && (err.status === 402 || err.status === 429)) setError(c.noCredits);
        else if (err instanceof ApiError && err.status === 409) setError(c.conflict);
        else if (err instanceof ApiError && err.status === 422) {
          const reasons: Record<string,string> = {
            ACADEMIC_DRAFT_NEEDS_FIELDWORK: c.needsFieldwork, ACADEMIC_DRAFT_NEEDS_SOURCES: c.needsSources,
            ACADEMIC_DRAFT_NEEDS_EVIDENCE: c.needsEvidence, ACADEMIC_DRAFT_UNSUPPORTED: c.unsupported,
          };
          setError(reasons[err.code ?? ""] ?? c.evidenceRequired);
        }
        else setError(err instanceof ApiError && err.status === 400 ? err.message : c.suggestionError);
      }
    } finally {
      // The reservation can advance the shared revision even if the provider fails.
      if (alive.current) {
        await onRefresh();
        if (alive.current) {
          setPending(null);
          onGenerate(false);
        }
      }
      inFlight.current = null;
    }
  }

  return <div className={styles.composer}>
    <button type="button" className={styles.tool} aria-expanded={expanded} disabled={busy || !!pending}
      onClick={() => setExpanded(!expanded)}><Sparkles size={16} aria-hidden />{c.suggest}</button>
    {expanded && <div className={styles.composerForm}>
      <label>{c.focus}<input value={focus} maxLength={800} disabled={!!pending} placeholder={c.focusHint}
        onChange={e => setFocus(e.target.value)} /></label>
      <details><summary>{c.fieldwork}</summary><label><span>{c.fieldworkHint}</span>
        <textarea aria-label={c.fieldwork} disabled={!!pending} value={notes} rows={3} maxLength={6000}
          onChange={e => setNotes(e.target.value)} /></label></details>
      <div className={styles.generateOptions}>
        <div><button type="button" className={styles.secondary} disabled={busy || !!pending} onClick={() => void generate("preview")}>
          <Sparkles size={15} aria-hidden />{pending === "preview" ? c.generating : c.generate}</button>
          <small>{c.singleHint}</small></div>
        <div>{pending === "chapter"
          ? <button type="button" className={styles.secondary} disabled={stopping} onClick={() => {
            setStopping(true); inFlight.current?.abort();
          }}>{stopping ? c.stopping : c.stopDraft}</button>
          : <button type="button" className={styles.secondary} disabled={busy || !!pending || isDirty || !chapter || chapter.wordCount >= chapter.targetWords}
              onClick={() => void generate("chapter")}>{c.fullDraft}</button>}
          <small>{c.fullDraftHint} {isDirty ? c.saveFirst : ""}</small></div>
      </div>
      {message && <p role="status" className={styles.feedback}>{message}</p>}
      {error && <p role="alert" className={styles.problem}>{error}</p>}
      {preview && <div className={styles.preview}><strong>{c.suggestion}</strong><p dir="auto">{formatText(preview.text)}</p>
        {support.length > 0 && <details className={styles.support}><summary>{c.support}</summary>
          {support.map((entry, index) => <blockquote key={index}><q dir="auto">{entry.excerpt}</q>
            <cite>{[entry.title ?? entry.kind, entry.locator].filter(Boolean).join(" · ")}</cite></blockquote>)}
        </details>}
        <button type="button" className={styles.primary} disabled={busy} onClick={() => {
          onAdd(preview.text); setPreview(undefined); setExpanded(false);
        }}><Plus size={15} aria-hidden />{c.add}</button>
      </div>}
    </div>}
  </div>;
}
