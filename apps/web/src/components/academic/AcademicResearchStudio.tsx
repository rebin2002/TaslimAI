"use client";
import { useCallback, useEffect, useMemo, useId, useRef, useState, useSyncExternalStore } from "react";
import Link from "next/link";
import { ArrowUpRight, BookOpen, BookOpenCheck, ChevronDown, Compass, FileDown, FilePenLine, Globe2, ListChecks, NotebookPen, Search, ShieldCheck } from "lucide-react";
import type { AcademicProjectDto } from "@/lib/api";
import { useAuth } from "@/components/AuthProvider";
import { useLocale } from "@/components/LocaleProvider";
import { createAcademicLabels, createAcademicTranslator } from "./academicStrings";
import { academicAssetsRoute, academicStandardRoute } from "./academicRoutes";
import {
  applyDisciplineDefaults,
  hasBlockingIssue,
  validateAcademicBrief,
  type AcademicBrief,
} from "./academicBrief";
import type { AcademicSource } from "./academicSourceLibrary";
import {
  clearWorkspaceDraft,
  createInitialWorkspaceState,
  readWorkspaceDraft,
  pruneEvidenceNotes,
  resizeChapterPlan,
  setEvidenceNote,
  writeWorkspaceDraft,
  type AcademicTab,
  type AcademicWorkspaceState,
} from "./academicStudioState";
import { academicStudioShellCopy } from "./academicStudioShellCopy";
import { AcademicBriefForm } from "./AcademicBriefForm";
import { AcademicWorkflowPanel, type AcademicWorkflowSection } from "./AcademicWorkflowPanel";
import { AcademicSourcesPanel } from "./AcademicSourcesPanel";
import { AcademicEvidencePanel } from "./AcademicEvidencePanel";
import { AcademicChaptersPanel } from "./AcademicChaptersPanel";
import styles from "./AcademicResearchStudio.module.css";
import shell from "./AcademicStudioShell.module.css";

const sections = [
  { id: "plan", icon: Compass },
  { id: "sources", icon: Search },
  { id: "evidence", icon: ListChecks },
  { id: "chapters", icon: NotebookPen },
  { id: "export", icon: FileDown },
] as const;

const mobileQuery = "(max-width: 780px)";
function trackLayout(update: () => void) {
  const media = window.matchMedia(mobileQuery);
  media.addEventListener("change", update);
  return () => media.removeEventListener("change", update);
}

export type AcademicResearchStudioProps = {
  /** Optional host override for tests and embedding. */
  initialState?: AcademicWorkspaceState;
  initialProjectId?: string;
};

/** The authenticated scope a draft belongs to: user identity plus workspace. */
type AcademicDraftPrincipal = {
  userId: string | null;
  workspaceId: string | null;
};

/**
 * Stable, non-secret scope label for one (user, workspace) principal. Used only
 * as a React reconciliation key so an identity change remounts the workspace
 * subtree; it is never rendered, persisted or sent anywhere.
 */
function academicOwnerKey(principal: AcademicDraftPrincipal): string {
  return `${principal.userId ?? "anon"}::${principal.workspaceId ?? "none"}`;
}

export function AcademicResearchStudio({ initialState, initialProjectId }: AcademicResearchStudioProps = {}) {
  const { user, workspace, refresh } = useAuth();

  const principal = useMemo(
    () => ({ userId: user?.id ?? null, workspaceId: workspace?.id ?? null }),
    [user?.id, workspace?.id],
  );

  // A second tab signing in as another student replaces the shared cookie-backed
  // session without touching this tab's in-memory tree. Revalidate on foreground
  // so the identity-keyed remount below happens on the next render rather than
  // only after a reload; the academic surface itself still makes no other call.
  useEffect(() => {
    let inFlight = false;
    const revalidate = () => {
      if (typeof document === "undefined" || document.visibilityState !== "visible" || inFlight) return;
      inFlight = true;
      void Promise.resolve().then(() => refresh()).finally(() => {
        inFlight = false;
      });
    };
    if (typeof document === "undefined") return;
    document.addEventListener("visibilitychange", revalidate);
    window.addEventListener("focus", revalidate);
    return () => {
      document.removeEventListener("visibilitychange", revalidate);
      window.removeEventListener("focus", revalidate);
    };
  }, [refresh]);

  // Identity-keyed subtree: the workspace state is not merely cleared, it is
  // unmounted, so no child component keeps an input buffer of the previous
  // student's private brief.
  return <AcademicWorkspace key={JSON.stringify([academicOwnerKey(principal), initialProjectId])} principal={principal} initialState={initialState} initialProjectId={initialProjectId} />;
}

type AcademicWorkspaceProps = {
  principal: AcademicDraftPrincipal;
  initialState?: AcademicWorkspaceState;
  initialProjectId?: string;
};

export function AcademicWorkspace({ principal, initialState, initialProjectId }: AcademicWorkspaceProps) {
  const { locale } = useLocale();
  const ta = useMemo(() => createAcademicTranslator(locale), [locale]);
  const labels = useMemo(() => createAcademicLabels(ta), [ta]);

  /**
   * Ownership is decided on the derived scope label, never on object identity: a host may
   * legitimately rebuild the `principal` object on each render, and comparing references
   * would then re-enter the reset below every single render and trip React's
   * "too many re-renders" guard.
   */
  const ownerKey = academicOwnerKey(principal);

  /**
   * The principal the in-memory state belongs to, plus whether the host seed has been
   * consumed for it. Nothing may be rendered for, read into, or persisted from this
   * instance unless it matches the current principal, so a reused instance cannot carry
   * one student's brief into another student's session. `AcademicResearchStudio`
   * additionally keys this subtree by the principal, so in the shipped route the state is
   * unmounted rather than merely reset; the fence below is what makes the guarantee hold
   * for any host that embeds the workspace directly.
   */
  const [owner, setOwner] = useState(ownerKey);
  const [seedConsumed, setSeedConsumed] = useState(initialState !== undefined);
  const [state, setState] = useState<AcademicWorkspaceState>(() => initialState ?? createInitialWorkspaceState());
  const [draftStatus, setDraftStatus] = useState("");
  const sources = state.sources;
  const [project, setProject] = useState<AcademicProjectDto | null>(null);
  const [exportOpen, setExportOpen] = useState(false);
  const manuscriptDirty = useRef(false);
  const setManuscriptDirty = useCallback((dirty: boolean) => { manuscriptDirty.current = dirty; }, []);
  const section: AcademicWorkflowSection = exportOpen ? "export" : state.tab;
  const copy = academicStudioShellCopy(locale);
  const tabPrefix = useId();
  const panelRef = useRef<HTMLElement>(null);
  const previousSection = useRef(section);
  const mobile = useSyncExternalStore(trackLayout, () => window.matchMedia(mobileQuery).matches, () => false);

  /**
   * Live owner, as of the last commit. Handlers and deferred reads compare against it so
   * a callback captured under one identity cannot write under the next one. It is only
   * ever touched outside render, because render decisions belong to `owner` above.
   */
  const liveOwnerRef = useRef(ownerKey);

  // Fail closed during render, before any commit: when the principal moves while this
  // instance stays mounted, the previous student's workspace is destroyed here rather
  // than painted and offered for saving. Setting state during render makes React re-run
  // this component immediately, so the stale value is never committed to the DOM, and the
  // host seed - which belongs to the identity that received it - is not carried over.
  if (owner !== ownerKey) {
    setOwner(ownerKey);
    setSeedConsumed(false);
    setState(createInitialWorkspaceState());
    setDraftStatus("");
    setProject(null);
    setExportOpen(false);
  }

  useEffect(() => {
    if (previousSection.current !== section && panelRef.current && panelRef.current.getBoundingClientRect().top < 0) {
      panelRef.current.scrollIntoView({block: "start", behavior: "instant"});
    }
    previousSection.current = section;
  }, [section]);

  useEffect(() => {
    liveOwnerRef.current = ownerKey;
    manuscriptDirty.current = false;
  }, [ownerKey]);

  const stateBelongsToPrincipal = useCallback(
    () => liveOwnerRef.current === ownerKey,
    [ownerKey],
  );

  /**
   * Restore the identity-scoped draft after hydration so the first client render
   * matches the server render. Same shape as `ProductAdInputWizard`: the browser
   * read happens outside the committed render. It is additionally re-checked
   * against the owner the read was scheduled for, so one account's draft can
   * never land in another's session even if the identity moves inside this
   * microtask window. An absent draft leaves an empty workspace - never the
   * previous identity's data.
   */
  useEffect(() => {
    if (initialState && seedConsumed) return;
    const scheduledFor = ownerKey;
    let cancelled = false;
    queueMicrotask(() => {
      if (cancelled || scheduledFor !== liveOwnerRef.current) return;
      const restored = readWorkspaceDraft(principal);
      if (restored && liveOwnerRef.current === scheduledFor) setState({ ...restored, tab: "plan" });
    });
    return () => {
      cancelled = true;
    };
  }, [initialState, initialProjectId, seedConsumed, ownerKey, principal]);

  const brief = state.brief;
  const issues = useMemo(() => validateAcademicBrief(brief), [brief]);
  const blocked = hasBlockingIssue(issues);

  /**
   * Single mutation entry point: it re-asserts that the value being written
   * belongs to the current principal, and refuses an edit whose closure was
   * captured under a different identity.
   */
  const mutate = useCallback((updater: (current: AcademicWorkspaceState) => AcademicWorkspaceState) => {
    if (liveOwnerRef.current !== ownerKey) return;
    setState(updater);
  }, [ownerKey]);

  /** Replacing the library also drops evidence notes that referenced removed records. */
  const setSources = useCallback((next: AcademicSource[]) => {
    mutate((current) => ({ ...current, sources: next, evidenceNotes: pruneEvidenceNotes(current.evidenceNotes, next) }));
  }, [mutate]);

  const updateBrief = useCallback((patch: Partial<AcademicBrief>) => {
    mutate((current) => {
      const nextBrief = { ...current.brief, ...patch };
      const chapters = nextBrief.level !== current.brief.level || nextBrief.deliverable !== current.brief.deliverable
        ? resizeChapterPlan(current.chapters, nextBrief.level, nextBrief.deliverable) : current.chapters;
      return { ...current, brief: nextBrief, chapters };
    });
  }, [mutate]);

  const updateRequirements = useCallback((patch: Partial<AcademicBrief["requirements"]>) => {
    mutate((current) => ({ ...current, brief: { ...current.brief, requirements: { ...current.brief.requirements, ...patch } } }));
  }, [mutate]);

  const applyDiscipline = useCallback(() => {
    if (!stateBelongsToPrincipal()) {
      setDraftStatus(ta("draft.identityChanged"));
      return;
    }
    mutate((current) => ({ ...current, brief: applyDisciplineDefaults(current.brief, current.brief.discipline) }));
    setDraftStatus(ta("plan.disciplineApplied"));
  }, [mutate, stateBelongsToPrincipal, ta]);

  const canLeaveProject = useCallback(() => {
    if (!manuscriptDirty.current) return true;
    if (!window.confirm(copy.discard)) return false;
    setManuscriptDirty(false);
    return true;
  }, [copy.discard, setManuscriptDirty]);

  const selectSection = useCallback((next: AcademicWorkflowSection) => {
    if (next === section) return true;
    if (!canLeaveProject()) return false;
    setExportOpen(next === "export");
    if (next !== "export") mutate(current => ({ ...current, tab: next }));
    return true;
  }, [canLeaveProject, mutate, section]);

  const saveDraft = useCallback(() => {
    // Fail closed: state that is not provably this principal's is never written
    // under this principal's draft key.
    if (!stateBelongsToPrincipal()) {
      setDraftStatus(ta("draft.identityChanged"));
      return;
    }
    const saved = writeWorkspaceDraft(state, principal);
    setDraftStatus(saved ? ta("draft.saved") : ta("draft.unavailable"));
  }, [state, principal, stateBelongsToPrincipal, ta]);

  const resetDraft = useCallback(() => {
    if (!stateBelongsToPrincipal()) {
      setDraftStatus(ta("draft.identityChanged"));
      return;
    }
    if (!window.confirm(copy.reset)) return;
    clearWorkspaceDraft(principal);
    setState(createInitialWorkspaceState());
    setDraftStatus(ta("draft.cleared"));
  }, [principal, stateBelongsToPrincipal, ta, copy.reset]);

  const panelFor = (tab: AcademicTab) => {
    if (tab === "sources") {
      return (
        <AcademicSourcesPanel
          sources={sources}
          onLibraryChange={setSources}
          citationStyle={brief.citationStyle}
          allowedSourceTypes={brief.requirements.allowedSourceTypes}
          requireFullText={brief.requirements.requireFullText}
          t={ta}
          labels={labels}
          // Search is workspace-scoped on the server, so the panel gets the same scope the
          // draft is keyed by. Without it the search surface is honestly absent, not stubbed.
          workspaceId={principal.workspaceId}
        />
      );
    }
    if (tab === "evidence") {
      return (
        <AcademicEvidencePanel
          sources={sources}
          questions={brief.reviewQuestions}
          notes={state.evidenceNotes}
          onNoteChange={(sourceId, questionIndex, text) =>
            mutate((current) => ({ ...current, evidenceNotes: setEvidenceNote(current.evidenceNotes, sourceId, questionIndex, text) }))
          }
          t={ta}
          labels={labels}
        />
      );
    }
    if (tab === "chapters") {
      return (
        <AcademicChaptersPanel
          chapters={state.chapters}
          level={brief.level}
          deliverable={brief.deliverable}
          wordCountLimit={brief.requirements.wordCount}
          onChange={(chapters) => mutate((current) => ({ ...current, chapters }))}
          t={ta}
        />
      );
    }
    return null;
  };

  const briefForm = (
    <AcademicBriefForm
      brief={brief} language={locale} issues={issues} onChange={updateBrief}
      onRequirementsChange={updateRequirements} onApplyDisciplineDefaults={applyDiscipline}
      t={ta} labels={labels}
    />
  );
  const fallback = section !== "plan" && (
    <div className={shell.emptyStep}>
      <p>{copy.ready}</p>
      <button type="button" className={styles.primaryButton} onClick={() => selectSection("plan")}>{copy.backToPlan}</button>
      {section !== "export" && <details className={styles.briefDisclosure}>
        <summary><NotebookPen size={16} aria-hidden="true" />{copy.notebook}<ChevronDown size={15} aria-hidden="true" /></summary>
        <div>{panelFor(section)}</div>
      </details>}
    </div>
  );
  const guardLink = (event: { preventDefault(): void }) => { if (!canLeaveProject()) event.preventDefault(); };
  const sectionNames = { plan: ta("tab.plan"), sources: ta("tab.sources"), evidence: ta("tab.evidence"), chapters: ta("tab.chapters"), export: copy.export };

  return (
    <div className={`${shell.page} academic-studio-page`}>
      <header className={`${shell.hero} ${project ? shell.projectHero : ""}`}>
        <div className={shell.heroCopy}>
          <div className={shell.breadcrumb}>
            <Link href="/create" onNavigate={guardLink}>{copy.create}</Link><span aria-hidden="true" /><span aria-current="page">{ta("page.eyebrow")}</span>
          </div>
          <h1>{ta("page.title")}</h1>
          {!project && <p>{copy.intro}</p>}
        </div>
        <div className={shell.heroLinks}>
          <Link href={academicAssetsRoute} onNavigate={guardLink}><BookOpen size={15} aria-hidden="true" /><span>{copy.savedReports}</span><ArrowUpRight size={13} aria-hidden="true" /></Link>
          <Link href={academicStandardRoute} onNavigate={guardLink}><Globe2 size={15} aria-hidden="true" /><span>{ta("mode.standardTitle")}</span><ArrowUpRight size={13} aria-hidden="true" /></Link>
        </div>
      </header>

      <div className={shell.layout}>
        <aside className={shell.rail}>
          <div className={shell.railTitle}><BookOpenCheck size={17} aria-hidden="true" /><h2>{copy.journey}</h2></div>
          <div className={shell.stageNav} role="tablist" aria-label={copy.journey} aria-orientation={mobile ? "horizontal" : "vertical"}>
            {sections.map(({ id, icon: Icon }, index) => (
              <button type="button" key={id} role="tab" aria-label={sectionNames[id]} aria-selected={section === id}
                id={`${tabPrefix}-${id}`} aria-controls={`${tabPrefix}-panel`} tabIndex={section === id ? 0 : -1}
                className={shell.stage} onClick={() => selectSection(id)}
                onKeyDown={event => {
                  const rtl = event.currentTarget.closest("[dir]")?.getAttribute("dir") === "rtl";
                  const forward = mobile ? (rtl ? "ArrowLeft" : "ArrowRight") : "ArrowDown";
                  const back = mobile ? (rtl ? "ArrowRight" : "ArrowLeft") : "ArrowUp";
                  const offset = event.key === forward ? 1 : event.key === back ? -1 : 0;
                  if (!offset && event.key !== "Home" && event.key !== "End") return;
                  event.preventDefault();
                  const targetIndex = event.key === "Home" ? 0 : event.key === "End" ? sections.length - 1 : (index + offset + sections.length) % sections.length;
                  const next = sections[targetIndex].id;
                  if (selectSection(next)) document.getElementById(`${tabPrefix}-${next}`)?.focus();
                }}>
                <span className={shell.stageIcon}><Icon size={17} strokeWidth={1.7} aria-hidden="true" /></span>
                <span className={shell.stageLabel}><strong>{sectionNames[id]}</strong><small>{id === "export" ? copy.exportHint : copy[id]}</small></span>
              </button>
            ))}
          </div>
          <p className={shell.private}><ShieldCheck size={14} aria-hidden="true" />{ta("page.privacyLine")}</p>
        </aside>

        <section ref={panelRef} className={shell.paper} role="tabpanel" id={`${tabPrefix}-panel`} aria-labelledby={`${tabPrefix}-${section}`} tabIndex={0}>
          <div className={shell.paperHeader}>
            <div className={shell.paperTitle}>
              <span className={shell.stepIndex}>{new Intl.NumberFormat(locale, {minimumIntegerDigits: 2}).format(sections.findIndex(step => step.id === section) + 1)}</span>
              <h2>{section === "plan" && !project ? ta("setup.heading") : sectionNames[section]}</h2>
            </div>
            {!project && (
              <div className={shell.draftActions}>
                <button type="button" className={shell.saveDraft} onClick={saveDraft}><FilePenLine size={14} aria-hidden="true" />{ta("action.saveDraft")}</button>
                <details className={shell.more}>
                  <summary aria-label={ta("action.reset")}><ChevronDown size={14} aria-hidden="true" /></summary>
                  <button type="button" onClick={resetDraft}>{ta("action.reset")}</button>
                </details>
              </div>
            )}
          </div>
          {draftStatus && !project ? <p className={shell.feedback} role="status">{draftStatus}</p> : null}
          <AcademicWorkflowPanel key={ownerKey}
            workspaceId={principal.workspaceId} initialProjectId={initialProjectId} brief={brief}
            chapterHeadings={state.chapters.some(chapter => !chapter.fromTemplate) ? state.chapters.map(chapter => chapter.title) : []}
            language={locale} t={ta} labels={labels} canStart={!blocked}
            section={section} onSectionChange={selectSection} onProjectChange={setProject}
            canLeaveProject={canLeaveProject} onManuscriptDirtyChange={setManuscriptDirty}
            briefForm={briefForm} sectionFallback={fallback}
          />
        </section>
      </div>
    </div>
  );
}
