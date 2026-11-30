"use client";

import { useId, useLayoutEffect, useRef, useState } from "react";
import { ApiError, api, type AcademicWritingMode, type AcademicWritingPreview } from "@/lib/api";
import { clearAcademicExportMemory } from "@/lib/academicExportApi";
import type { AcademicStringKey, AcademicTranslate } from "./academicStrings";
import styles from "./AcademicResearchStudio.module.css";

export function AcademicWritingReview({ projectId, reportJobId, mode, t, disabled = false, onReload, onSavingChange }: {
  projectId: string;
  reportJobId: string;
  mode: AcademicWritingMode;
  t: AcademicTranslate;
  disabled?: boolean;
  onReload: (writingSaved?: boolean) => Promise<void>;
  onSavingChange?: (saving: boolean) => void;
}) {
  const heading = useId();
  const [preview, setPreview] = useState<AcademicWritingPreview | null>(null);
  const [working, setWorking] = useState<"preview" | "save" | null>(null);
  const [notice, setNotice] = useState<AcademicStringKey | null>(null);
  const live = useRef(false);
  const locked = useRef(false);
  const trigger = useRef<HTMLButtonElement>(null);
  const previewHeading = useRef<HTMLHeadingElement>(null);

  // Both hosts key this component to the exact report within their identity-bound subtree.
  useLayoutEffect(() => {
    live.current = true;
    return () => { live.current = false; };
  }, []);
  useLayoutEffect(() => {
    if (preview) previewHeading.current?.focus();
  }, [preview]);

  function matches(result: AcademicWritingPreview) {
    return result.projectId === projectId && result.reportJobId === reportJobId;
  }

  async function open() {
    if (locked.current || disabled) return;
    locked.current = true;
    setWorking("preview");
    setNotice(null);
    try {
      const result = await api.getAcademicWriting(projectId);
      if (!live.current) return;
      if (!matches(result)) throw new Error("Report mismatch");
      if (result.mode !== mode) await onReload();
      if (live.current) setPreview(result);
    } catch {
      if (live.current) setNotice("writing.failed");
    } finally {
      locked.current = false;
      if (live.current) setWorking(null);
    }
  }

  function close() {
    setPreview(null);
    trigger.current?.focus();
  }

  async function save() {
    if (!preview || locked.current || disabled || !preview.changes.length) return;
    locked.current = true;
    setWorking("save");
    setNotice(null);
    onSavingChange?.(true);
    const target = preview.mode === "original" ? "humanized" : "original";
    try {
      const saved = await api.setAcademicWriting(projectId, target, preview.revision, preview.previewToken);
      if (!matches(saved) || saved.mode !== target) throw new Error("Report mismatch");
      // A saved wording change invalidates only this report's previous formatting snapshot.
      clearAcademicExportMemory(reportJobId);
      if (!live.current) return;
      close();
      await onReload(true);
      if (live.current) setNotice(target === "original" ? "writing.restored" : "writing.applied");
    } catch (error) {
      if (!live.current) return;
      close();
      if (error instanceof ApiError && error.status === 409) {
        setNotice("writing.stale");
        await onReload().catch(() => {});
      } else {
        setNotice("writing.failed");
      }
    } finally {
      locked.current = false;
      if (live.current) {
        setWorking(null);
        onSavingChange?.(false);
      }
    }
  }

  const restoring = preview?.mode === "humanized";
  return (
    <div className={styles.writingTools}>
      <button ref={trigger} type="button" className={styles.secondaryButton} disabled={disabled || Boolean(working)}
        aria-expanded={Boolean(preview)} onClick={() => preview ? close() : void open()}>
        {t(mode === "humanized" ? "writing.restore" : "writing.open")}
      </button>
      {preview ? <section className={styles.workflowArtifact} aria-labelledby={heading}>
        <h5 id={heading} ref={previewHeading} tabIndex={-1}>{t("writing.preview")}</h5>
        {preview.changes.length > 0 ? <>
          <p>{t(restoring ? "writing.restoreExplain" : "writing.explain")}</p>
          {preview.changes.map(change => (
            <div key={JSON.stringify([change.chapterId, change.blockId])}>
              <h6>{change.heading}</h6>
              <dl className={styles.writingComparison}>
                <div><dt>{t("writing.original")}</dt><dd dir="auto">{change.originalText}</dd></div>
                <div><dt>{t("writing.revised")}</dt><dd dir="auto">{change.humanizedText}</dd></div>
              </dl>
              {change.citationIds.length ? <p>{t("workflow.citations")} · {change.citationIds.join(", ")}</p> : null}
            </div>
          ))}
        </> : <p>{t("writing.unchanged")}</p>}
        <div className={styles.barActions}>
          {preview.changes.length > 0 ? <button type="button" className={styles.primaryButton}
            onClick={() => void save()} disabled={disabled || Boolean(working)}>
            {t(restoring ? "writing.confirmRestore" : "writing.apply")}
          </button> : null}
          <button type="button" className={styles.secondaryButton} onClick={close} disabled={Boolean(working)}>{t("writing.cancel")}</button>
        </div>
      </section> : null}
      {working || notice ? <p role={notice === "writing.stale" || notice === "writing.failed" ? "alert" : "status"}>
        {t(working === "preview" ? "writing.loading" : working === "save" ? "writing.saving" : notice!)}
      </p> : null}
    </div>
  );
}
