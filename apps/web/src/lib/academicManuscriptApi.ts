import { request } from "./api";
import { downloadAcademicExport, type AcademicExportFormat } from "./academicExportApi";

export type ManuscriptChapter = { id: string; heading: string; targetWords: number; text: string; wordCount: number };
export type ManuscriptSource = { id: string; title: string; label: string };
export type Manuscript = {
  projectId: string;
  title: string;
  language: string;
  revision: number;
  targetWords: number;
  wordCount: number;
  chapters: ManuscriptChapter[];
  sources: ManuscriptSource[];
};
export type PassageSupport = { kind: string; title?: string | null; locator?: string | null; excerpt: string };
export type PassageSuggestion = { revision: number; text: string; paragraphs: {text: string; citationSourceIds: string[]; support?: PassageSupport[]}[] };
export type SuggestionInput = { expectedRevision: number; focus?: string; currentText?: string; fieldworkNotes?: string; requestId: string };

const manuscriptPath = (projectId: string) => `/api/academic-projects/${encodeURIComponent(projectId)}/manuscript`;
const chapterPath = (projectId: string, chapterId: string) => `${manuscriptPath(projectId)}/chapters/${encodeURIComponent(chapterId)}`;

export const manuscriptApi = {
  get: (id: string, signal?: AbortSignal) => request<Manuscript>(manuscriptPath(id), { cache: "no-store", signal }),
  save: (id: string, chapterId: string, expectedRevision: number, text: string) =>
    request<Manuscript>(chapterPath(id, chapterId), { method: "PUT", body: JSON.stringify({ expectedRevision, text }) }, true),
  target: (id: string, expectedRevision: number, targetWords: number) =>
    request<Manuscript>(`${manuscriptPath(id)}/target`, { method: "POST", body: JSON.stringify({ expectedRevision, targetWords }) }, true),
  suggest: (id: string, chapterId: string, input: SuggestionInput, signal?: AbortSignal) =>
    request<PassageSuggestion>(`${chapterPath(id, chapterId)}/suggest`, { method: "POST", body: JSON.stringify(input), signal }, true),
  download: (id: string, expectedRevision: number, format: AcademicExportFormat, aiDisclosureText?: string, configurationId?: string) =>
    downloadAcademicExport(`${manuscriptPath(id)}/export`, { expectedRevision, format, aiDisclosureText, configurationId }),
};
