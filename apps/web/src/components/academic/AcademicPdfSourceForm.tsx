"use client";

import { useEffect, useId, useRef, useState, type FormEvent } from "react";
import { api, ApiError, type AcademicPdfPreview } from "@/lib/api";
import type { SourceChange } from "./AcademicProjectSourceIntake";
import { asKey, type AcademicTranslate } from "./academicStrings";
import styles from "./AcademicResearchStudio.module.css";

const pdfTypes = ["other", "journal_article", "book", "book_chapter", "report", "thesis"] as const;
const normalize = (value: string) => value.trim().replace(/\s+/gu, " ");

export function AcademicPdfSourceForm({ projectId, revision, busy, commit, onConflict, t, forManuscript = false }: {
  forManuscript?: boolean;
  projectId: string;
  revision: number;
  busy: boolean;
  commit: SourceChange;
  onConflict: () => Promise<void>;
  t: AcademicTranslate;
}) {
  const [file, setFile] = useState<File | null>(null);
  const [preview, setPreview] = useState<AcademicPdfPreview | null>(null);
  const [loading, setLoading] = useState(false);
  const [issue, setIssue] = useState("");
  const [page, setPage] = useState(0);
  const [passage, setPassage] = useState("");
  const [title, setTitle] = useState("");
  const [authors, setAuthors] = useState("");
  const authorHelpId = useId();
  const [year, setYear] = useState("");
  const [doi, setDoi] = useState("");
  const [url, setUrl] = useState("");
  const [sourceType, setSourceType] = useState("other");
  const live = useRef(false);
  useEffect(() => {
    live.current = true;
    return () => { live.current = false; };
  }, []);

  async function upload(event: FormEvent) {
    event.preventDefault();
    if (!file || loading || busy) return;
    setIssue("");
    if (!file.name.toLowerCase().endsWith(".pdf") || !file.size || file.size > 25 * 1024 * 1024) {
      setIssue(t("intake.fileLimit"));
      return;
    }
    setLoading(true);
    try {
      const result = await (forManuscript ? api.previewAcademicPdf(projectId, file, revision, true) : api.previewAcademicPdf(projectId, file, revision));
      if (!live.current) return;
      setPreview(result);
      setPage(result.pages[0]?.pageNumber ?? 0);
      setPassage("");
      if (!result.pages.length) setIssue(t("intake.pdfUnreadable"));
    } catch (error) {
      if (!live.current) return;
      if (error instanceof ApiError && error.status === 409) await onConflict().catch(() => {});
      else setIssue(t(error instanceof ApiError && error.status === 413 ? "intake.fileLimit" :
        error instanceof ApiError && error.status === 503 ? "intake.pdfUnavailable" : "intake.pdfUnreadable"));
    } finally {
      if (live.current) setLoading(false);
    }
  }

  const pageText = preview?.pages.find(item => item.pageNumber === page)?.text ?? "";
  const words = normalize(passage);
  const valid = Boolean(words && words.length <= 400 && words.split(" ").length <= 25 && normalize(pageText).includes(words));
  const clearFile = (next: File | null) => {
    setFile(next); setPreview(null); setIssue(""); setPassage(""); setTitle("");
    setAuthors(""); setYear(""); setDoi(""); setUrl(""); setSourceType("other");
  };
  function add(event: FormEvent) {
    event.preventDefault();
    if (!preview || !valid || !title.trim() || busy) return;
    void commit(() => api.addAcademicPdf(projectId, { expectedRevision: revision, ...(forManuscript ? {forManuscript: true} : {}), fileId: preview.fileId, pageNumber: page,
      passage: words, title: title.trim(), sourceType, authors: authors.split(/[\r\n;؛]+/u).map(name => name.trim()).filter(Boolean),
      publicationYear: year ? Number(year) : undefined, doi: doi.trim() || undefined, url: url.trim() || undefined }));
  }
  return <>
    <form className={styles.workflowControls} onSubmit={upload}>
      <label className={styles.field}><span className={styles.labelText}>{t("intake.file")}</span>
        <input type="file" className={styles.control} accept=".pdf,application/pdf" disabled={loading || busy}
          onChange={event => clearFile(event.target.files?.[0] ?? null)} />
      </label>
      <button type="submit" className={styles.secondaryButton} disabled={!file || busy || loading || Boolean(preview?.pages.length)}>
        {t(loading ? "workflow.working" : "intake.previewPdf")}
      </button>
    </form>
    {issue ? <p role="alert" className={styles.workflowError}>{issue}</p> : null}
    {preview && preview.pages.length > 0 ? <form className={styles.subGroup} onSubmit={add}>
      <fieldset className={styles.fieldset} disabled={busy}>
        <legend className={styles.legend}>{t("intake.reviewPdf")}</legend>
        {preview.bounded ? <p>{t("intake.bounded")}</p> : null}
        <label className={styles.field}><span className={styles.labelText}>{t("intake.page")}</span>
          <select value={page} className={styles.control} onChange={event => { setPage(Number(event.target.value)); setPassage(""); }}>
            {preview.pages.map(item => <option key={item.pageNumber} value={item.pageNumber}>{item.pageNumber}</option>)}
          </select>
        </label>
        <label className={styles.field}><span className={styles.labelText}>{t("intake.pageText")}</span>
          <textarea className={styles.control} readOnly dir="auto" rows={7} value={pageText}
            onSelect={event => {
              const element = event.currentTarget;
              if (element.selectionEnd > element.selectionStart) setPassage(element.value.slice(element.selectionStart, element.selectionEnd));
            }} />
        </label>
        <p>{t("intake.passageHint")}</p>
        <label className={styles.field}><span className={styles.labelText}>{t("intake.passage")}</span>
          <textarea className={styles.control} dir="auto" rows={3} value={passage} required aria-invalid={Boolean(words && !valid)}
            onChange={event => setPassage(event.target.value)} />
        </label>
        {words && !valid ? <p role="status" className={styles.workflowError}>{t("intake.invalidPassage")}</p> : null}
        <label className={styles.field}><span className={styles.labelText}>{t("intake.title")}</span>
          <input className={styles.control} value={title} maxLength={300} required onChange={event => setTitle(event.target.value)} />
        </label>
        <div className={styles.grid}>
          <label className={styles.field}><span className={styles.labelText}>{t("intake.sourceType")}</span>
            <select value={sourceType} className={styles.control} onChange={event => setSourceType(event.target.value)}>
              {pdfTypes.map(kind => <option key={kind} value={kind}>{t(asKey(`sourceType.${kind}`))}</option>)}
            </select>
          </label>
          <div className={styles.field}>
            <label className={styles.field}><span className={styles.labelText}>{t("intake.authors")}</span>
              <textarea className={styles.control} value={authors} rows={2} maxLength={4500}
                aria-describedby={authorHelpId} onChange={event => setAuthors(event.target.value)} />
            </label>
            <small id={authorHelpId}>{t("intake.authorHint")}</small>
          </div>
          <label className={styles.field}><span className={styles.labelText}>{t("intake.year")}</span>
            <input className={styles.control} type="number" min={1000} max={2100} value={year} onChange={event => setYear(event.target.value)} />
          </label>
          <label className={styles.field}><span className={styles.labelText}>DOI</span>
            <input className={styles.control} value={doi} maxLength={512} onChange={event => setDoi(event.target.value)} />
          </label>
          <label className={styles.field}><span className={styles.labelText}>{t("intake.url")}</span>
            <input className={styles.control} type="url" value={url} maxLength={2000} onChange={event => setUrl(event.target.value)} />
          </label>
        </div>
        <div><button type="submit" className={styles.primaryButton} disabled={!title.trim() || !valid || busy}>{t("intake.addPdf")}</button></div>
      </fieldset>
    </form> : null}
  </>;
}
