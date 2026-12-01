/**
 * Issue #1259 (Academic Research Studio) — composition, honesty and privacy tests.
 *
 * Renders the whole Phase A surface with the repo's `react-dom/server`
 * convention and provider mocks, using synthetic identities only. The point of
 * these assertions is the product's promise: the academic entry is real, the
 * standard entry is untouched, and nothing on the page implies a capability the
 * backend does not have.
 */
import { describe, expect, it, vi } from "vitest";
import { renderToStaticMarkup } from "react-dom/server";

const harness = vi.hoisted(() => ({ user: { id: "user-synth-1" }, workspace: { id: "ws-synth-1" } }));

vi.mock("@/components/AuthProvider", () => ({
  useAuth: () => ({ user: harness.user, workspace: harness.workspace, loading: false }),
}));

// The studio must not depend on the shared dictionary for its own copy, so the
// mock returns the key: any leaked i18n key becomes visible in the assertions.
vi.mock("@/components/LocaleProvider", () => ({
  useLocale: () => ({ t: (key: string) => key, locale: "en" }),
}));

import { AcademicResearchStudio, AcademicWorkspace } from "./AcademicResearchStudio";
import { createChapterPlan, createInitialWorkspaceState } from "./academicStudioState";
import { createDefaultBrief } from "./academicBrief";
import { verifiedSource } from "./academicTestHelpers";
import type { AcademicWorkspaceState } from "./academicStudioState";

/** Static markup -> visible text, with the entity escaping React applies undone. */
function toText(html: string): string {
  return html
    .replace(/<[^>]+>/g, " ")
    .replace(/&#x27;/g, "'")
    .replace(/&quot;/g, '"')
    .replace(/&amp;/g, "&")
    .replace(/\s+/g, " ");
}

function renderTab(state?: Partial<AcademicWorkspaceState>, loadingProjects = false) {
  const initialState: AcademicWorkspaceState = { ...createInitialWorkspaceState("masters"), ...state };
  return renderToStaticMarkup(loadingProjects ? <AcademicResearchStudio initialState={initialState} /> :
    <AcademicWorkspace principal={{userId: "user-synth-1", workspaceId: null}} initialState={initialState} />);
}

const rendered = renderTab();
const text = toText(rendered);

describe("AcademicResearchStudio header and entries", () => {
  it("renders one h1 naming the academic surface", () => {
    expect((rendered.match(/<h1/g) ?? [])).toHaveLength(1);
    expect(rendered).toContain("Academic Research Studio");
  });

  it("offers both research modes and keeps standard research reachable", () => {
    expect(rendered).toContain('href="/create/research"');
    expect(text).toContain("Standard research");
    expect(text).toContain("Academic Research");
    expect(rendered).toContain('aria-current="page"');
  });

  it("states the privacy position up front", () => {
    expect(text).toContain("stay in your workspace");
    expect(text).toContain("Save local draft");
  });
});

describe("AcademicResearchStudio brief form", () => {
  it("renders the level, discipline, style and methodology controls", () => {
    expect(text).toContain("Study level");
    expect(text).toContain("Master's");
    expect(text).toContain("Doctoral");
    expect(text).toContain("Discipline");
    expect(text).toContain("Citation style");
    expect(text).toContain("Methodology");
    expect(text).toContain("University requirements");
  });

  it("offers the five citation styles named in the issue", () => {
    for (const style of ["APA 7th", "Harvard", "Chicago", "IEEE", "Vancouver"]) expect(rendered).toContain(style);
  });

  it("lists scholarly source types rather than website-only sources", () => {
    for (const type of ["Journal article", "Book", "Thesis or dissertation", "Conference paper", "Report or grey literature"]) {
      expect(rendered, type).toContain(type);
    }
  });

  it("labels every text control", () => {
    const labels = rendered.match(/<label[^>]*for="[^"]+"/g) ?? [];
    expect(labels.length).toBeGreaterThan(8);
    // Each `for=` must point at a control id that is actually rendered.
    for (const match of labels) {
      const id = /for="([^"]+)"/.exec(match)?.[1];
      expect(id, match).toBeTruthy();
      expect(rendered, `missing control for ${id}`).toContain(`id="${id}"`);
    }
  });

  it("marks the required fields for assistive technology", () => {
    expect(rendered).toContain('aria-required="true"');
  });

  it("never relies on a placeholder as the only label", () => {
    // Every control needs a real accessible name: an explicit <label for>, an
    // implicit wrapping <label>, or aria-label / aria-labelledby.
    const ranges: [number, number][] = [];
    const open = /<label\b[^>]*>/g;
    const close = /<\/label>/g;
    let found = open.exec(rendered);
    while (found) {
      close.lastIndex = found.index;
      const end = close.exec(rendered);
      if (end) ranges.push([found.index, end.index]);
      found = open.exec(rendered);
    }
    const unlabelled = [...rendered.matchAll(/<input[^>]*>/g)]
      .filter(({ index, 0: tag }) => {
        if (/aria-label/.test(tag)) return false;
        const id = /id="([^"]+)"/.exec(tag)?.[1];
        if (id && rendered.includes(`for="${id}"`)) return false;
        return !ranges.some(([start, stop]) => index > start && index < stop);
      })
      .map((match) => match[0]);
    expect(unlabelled).toEqual([]);
  });
});

describe("AcademicResearchStudio stages", () => {
  it("offers five ordered steps and opens one workspace at a time", () => {
    expect(rendered).toContain('role="tablist"');
    expect(rendered.match(/role="tabpanel"/g)).toHaveLength(1);
    for (const tab of ["Plan", "Sources", "Evidence", "Chapters", "Export"]) expect(rendered).toContain(`aria-label="${tab}"`);
    expect(toText(renderTab({tab: "evidence"}))).not.toContain("University requirements");
  });

  it("loads the signed-in workspace before offering a fresh project", () => {
    const loading = renderTab(undefined, true);
    expect(loading).toContain('aria-selected="true"');
    expect(toText(loading)).toContain("Saved plans");
    expect(loading).not.toContain('data-academic-field="researchQuestion"');
  });

  it("keeps programme requirements and detailed scope behind native disclosures", () => {
    expect(rendered).toContain("Study and citation settings");
    expect(rendered).toContain("Scope and search terms");
    expect(text).not.toContain("Needs attention");
    expect(text).not.toContain("Choose how you want to research");
  });

  it("keeps locally saved notebook entries accessible from their relevant stage", () => {
    const evidenceState: Partial<AcademicWorkspaceState> = {
      tab: "evidence", sources: [verifiedSource()],
      brief: { ...createDefaultBrief("masters"), reviewQuestions: ["Which rule applies?"] },
    };
    expect(toText(renderTab(evidenceState))).toContain("Personal evidence notes");
    expect(toText(renderTab({tab: "chapters"}))).toContain("Chapter outline and word plan");
    expect(toText(renderTab({tab: "sources"}))).toContain("No sources yet");
  });
});

describe("AcademicResearchStudio honesty", () => {
  it("never exposes provider, model or cost information", () => {
    for (const tab of ["plan", "sources", "evidence", "chapters"] as const) {
      expect(toText(renderTab({ tab })).toLowerCase(), tab).not.toMatch(
        /openalex|crossref|google books|open library|pubmed|gpt|claude|gemini|llama|provider|model name|api key|tokens|credits|\$\d/,
      );
    }
  });

  it("does not render a raw translation key", () => {
    expect(text).not.toMatch(/\b(tab|page|field|sources|plan|evidence|chapters|mode|status|action|error|warning|stage|capability)\.[a-zA-Z]/);
  });


});

describe("AcademicResearchStudio with a filled brief", () => {
  const filledState: AcademicWorkspaceState = {
    ...createInitialWorkspaceState("doctoral"),
    chapters: createChapterPlan("doctoral", "EvidenceReview"),
    brief: {
      ...createDefaultBrief("doctoral"),
      deliverable: "EvidenceReview",
      discipline: "pharmacy_and_pharmacotherapy",
      citationStyle: "vancouver",
      methodologies: ["systematic_review"],
      researchQuestion: "How has pharmaceutical market access regulation evolved in the Kurdistan Region of Iraq since 2012?",
      reviewQuestions: ["Which pricing rule applies to essential medicines?"],
      geographicScope: "Kurdistan Region of Iraq",
      requirements: { wordCount: 40000, minimumSources: 60, minimumPeerReviewed: 40, allowedSourceTypes: ["journal_article", "thesis", "report"], requireFullText: true, referencingGuideNotes: "" },
    },
    sources: [verifiedSource()],
  };
  const filled = renderTab({ ...filledState, tab: "plan" });

  it("preserves saved question, scope and programme limit in the brief", () => {
    expect(filled).toContain("Kurdistan Region of Iraq");
    expect(filled).toContain("How has pharmaceutical market access regulation evolved");
    expect(filled).toContain('value="40000"');
    expect(filled).toContain("Which pricing rule applies to essential medicines?");
  });

  it("uses review sections for a doctoral evidence review", () => {
    // Section titles live in input values, so the markup is checked directly.
    const chaptersHtml = renderTab({ ...filledState, tab: "chapters" });
    expect(chaptersHtml).toContain('value="Review question and scope"');
    expect(chaptersHtml).toContain('value="Evidence from the literature"');
    expect(chaptersHtml).toContain("Chapter plan — Doctoral");
    expect(chaptersHtml).toMatch(/<input\b(?=[^>]*\bid="[^"]+-title")(?=[^>]*\bmaxlength="200")[^>]*>/i);
  });

  it("lists the verified source with its own identifier on the Sources tab", () => {
    const sourcesHtml = renderTab({ ...filledState, tab: "sources" });
    expect(sourcesHtml).toContain("Synthetic regulation of synthetic medicines");
    expect(sourcesHtml).toContain('href="https://doi.org/10.5555/synth.2023.0008"');
  });

  it("reports the full-text requirement honestly", () => {
    expect(filled).toMatch(/type="checkbox"[^>]*checked/);
    expect(filled).toContain("Only cite works I can read in full");
  });
});
