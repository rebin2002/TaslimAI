import { manuscriptApi, type Manuscript } from "@/lib/academicManuscriptApi";
import { manuscriptWords } from "./academicManuscriptText";

type ChapterRun = {
  manuscript: Manuscript;
  chapterId: string;
  focus?: string;
  fieldworkNotes?: string;
  signal: AbortSignal;
  onSaved: (manuscript: Manuscript) => void;
};

export type ChapterDraftResult = "target" | "stopped" | "no-progress" | "limit";

// A long run stays bounded even if a provider returns very short passages.
const maximumPassages = 24;

function fingerprint(paragraph: string) {
  return paragraph.normalize("NFKC").replace(/\[\[cite:[A-Za-z0-9_-]+\]\]/g, " ")
    .toLowerCase().replace(/[^\p{L}\p{M}\p{N}]+/gu, " ").trim();
}

export async function draftChapterToTarget(run: ChapterRun): Promise<ChapterDraftResult> {
  let manuscript = run.manuscript;
  for (let index = 0; index < maximumPassages; index++) {
    if (run.signal.aborted) return "stopped";
    const chapter = manuscript.chapters.find(ch => ch.id === run.chapterId);
    if (!chapter) throw new Error("The chapter is no longer available.");
    if (chapter.wordCount >= chapter.targetWords) return "target";

    // A request retains its ID if the API client retries the same authenticated call.
    // A running request may already be billable. Finish and save this passage before stopping.
    const suggestion = await manuscriptApi.suggest(manuscript.projectId, chapter.id, {
      expectedRevision: manuscript.revision, requestId: crypto.randomUUID(),
      focus: run.focus, fieldworkNotes: run.fieldworkNotes,
    });
    const existing = new Set(chapter.text.split(/\n+/).map(fingerprint));
    const paragraphs = suggestion.text.trim().split(/\n+/).map(line => line.trim()).filter(paragraph => {
      const normalized = fingerprint(paragraph);
      if (!normalized || existing.has(normalized)) return false;
      existing.add(normalized);
      return true;
    });
    const newPassage = paragraphs.join("\n\n");
    if (!manuscriptWords(newPassage)) {
      run.onSaved({...manuscript, revision: suggestion.revision});
      return "no-progress";
    }

    const text = chapter.text + (chapter.text ? "\n\n" : "") + newPassage;
    manuscript = await manuscriptApi.save(manuscript.projectId, chapter.id, suggestion.revision, text);
    run.onSaved(manuscript);
    const updated = manuscript.chapters.find(ch => ch.id === chapter.id);
    if (updated && updated.wordCount >= updated.targetWords) return "target";
    if (!updated || updated.wordCount <= chapter.wordCount) return "no-progress";
  }
  return run.signal.aborted ? "stopped" : "limit";
}
