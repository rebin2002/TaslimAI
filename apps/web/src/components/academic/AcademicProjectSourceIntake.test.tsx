// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api, ApiError, type AcademicProjectDto, type AcademicCatalogCandidate, type AcademicWorkflowSource } from "@/lib/api";
import { AcademicManuscriptSources } from "./AcademicManuscriptSources";
import { AcademicProjectSourceIntake } from "./AcademicProjectSourceIntake";
import { AcademicWorkflowOutputs } from "./AcademicWorkflowReview";
import { createAcademicTranslator } from "./academicStrings";

const t = createAcademicTranslator("en");
const project = {
  project: { projectId: "p1", revision: 8 }, stages: [],
  pendingApproval: { kind: "Synthesis" }, canEditSources: true,
} as unknown as AcademicProjectDto;
const complete = async (send: () => Promise<AcademicProjectDto>, onFailure?: (error: unknown) => void) => {
  try { return await send(); } catch (error) { onFailure?.(error); }
};
let root: Root;
let host: HTMLElement;
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  host = document.body.appendChild(document.createElement("div"));
  root = createRoot(host);
});
afterEach(() => {
  act(() => root.unmount());
  host.remove();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

const findButton = (label: string) => [...host.querySelectorAll("button")].find(button => button.textContent === label)!;
async function click(label: string) { await act(async () => findButton(label).click()); }
async function enter(node: HTMLInputElement | HTMLTextAreaElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(node), "value")!.set!.call(node, value);
    node.dispatchEvent(new Event("input", { bubbles: true }));
  });
}
const input = (label: string) => [...host.querySelectorAll("label")].find(el => el.querySelector("span")?.textContent === label)!
  .querySelector<HTMLInputElement | HTMLTextAreaElement>("input,textarea")!;
const render = async (saved = project) => act(async () => root.render(
  <AcademicProjectSourceIntake project={saved} busy={false} commit={complete} onConflict={vi.fn()} t={t} />,
));

describe("saved project source intake", () => {
  it("saves only the server-confirmed candidate for the query the student reviewed", async () => {
    const candidate = { sourceId: "id", title: "Market access", sourceType: "journal_article", authors: ["A. Author"],
      publicationYear: 2022, accessLevel: "Abstract", doi: "10.1234/work", isbn: null, url: null };
    vi.spyOn(api, "lookupAcademicSource").mockResolvedValue({ partial: false, candidates: [candidate] });
    const add = vi.spyOn(api, "addAcademicCatalogSource").mockResolvedValue(project);
    const reopen = vi.spyOn(api, "reviewAcademicSources").mockResolvedValue(project);
    await render();
    await click("Find by title or DOI");
    const query = input("Article or book title, or DOI");
    await enter(query, "Market access");
    await click("Find source");
    expect(host.textContent).toContain("A. Author");
    expect(add).not.toHaveBeenCalled();
    await enter(query, "10.1234/work");
    expect(findButton("Add to project")).toBeUndefined();
    await click("Find source");
    await click("Add to project");
    expect(add).toHaveBeenCalledWith("p1", "10.1234/work", "id", 8, undefined);
    await click("Review source selection again");
    expect(reopen).toHaveBeenCalledWith("p1", 8);
  });

  const article: AcademicCatalogCandidate = {
    title: "A strategic management process: the role of decision-making style and organisational performance",
    doi: "10.1108/jwam-10-2022-0074", authors: ["Tamilarasu Sinnaiah", "Sabrinah Adam", "Batiah Mahadi"],
    publicationYear: 2023, sourceId: "S000000000001", accessLevel: "Abstract", sourceType: "journal_article",
    isbn: null, url: null, confirmationToken: "confirmed-exact-record",
  };
  const record: AcademicWorkflowSource = { ...article, sourceId: "stored-source-id", screening: "Included",
    abstract: "An abstract for this study." };
  const current = { ...project, sourceCount: 0, maxDiscoverySources: 1,
    pendingApproval: { ...project.pendingApproval!, kind: "SourceLibrary" } };
  const withSource = { ...current, project: { ...project.project, revision: 9 }, sources: [record], sourceCount: 1 };

  async function lookup(candidate = article) {
    vi.spyOn(api, "lookupAcademicSource").mockResolvedValue({ partial: false, candidates: [candidate] });
    await click("Find by title or DOI");
    await enter(input("Article or book title, or DOI"), candidate.doi ?? candidate.title);
    await click("Find source");
    return host.querySelector<HTMLElement>('article')!;
  }

  it("confirms the exact article, prevents double submits, and identifies it by DOI after reopening", async () => {
    let finish!: (value: AcademicProjectDto) => void;
    const add = vi.spyOn(api, "addAcademicCatalogSource").mockReturnValue(new Promise(resolve => { finish = resolve; }));
    await render(current);
    let card = await lookup();
    expect(card.getAttribute("aria-label")).toBe(article.title);
    expect(card.textContent).toContain(article.authors.join(", "));
    await act(async () => {
      const button = findButton("Add to project");
      button.click(); button.click();
    });
    expect(add).toHaveBeenCalledExactlyOnceWith("p1", article.doi, article.sourceId, 8, article.confirmationToken);
    expect(findButton("Adding…").disabled).toBe(true);
    await act(async () => { finish(withSource); });
    await render(withSource);
    expect(card.querySelector("button")?.textContent).toBe("Added to project");
    expect(card.querySelector("button")?.disabled).toBe(true);
    expect(card.querySelector("a")?.getAttribute("href")).toBe("#academic-source-stored-source-id");
    expect(card.textContent).toContain("Check this source there");
    await act(async () => root.render(null));
    await render(withSource);
    card = await lookup();
    expect(card.querySelector("button")?.textContent).toBe("Already in project");
    expect(card.querySelector("button")?.disabled).toBe(true);
    expect(add).toHaveBeenCalledTimes(1);
  });

  it("keeps a full list actionable and lets a matching saved record gain a newly available abstract", async () => {
    const full = { ...current, sourceCount: 1, sources: [{ ...record, sourceId: "other", doi: "10.1111/other" }] };
    const add = vi.spyOn(api, "addAcademicCatalogSource").mockResolvedValue(withSource);
    await render(full);
    const card = await lookup();
    expect(findButton("Add to project").disabled).toBe(true);
    expect(card.textContent).toContain("Remove a record");
    expect(card.querySelector("a")?.getAttribute("href")).toBe("#academic-review-sources");
    await render({ ...full, sources: [{ ...record, accessLevel: "MetadataOnly", abstract: null }] });
    expect(findButton("Update source").disabled).toBe(false);
    await click("Update source");
    await render(withSource);
    expect(findButton("Source updated").disabled).toBe(true);
    expect(add).toHaveBeenCalledTimes(1);
  });

  it.each([false, true])("can refresh a legacy byline by matching DOI, with a previously reviewed PDF: %s", async hasPdf => {
    const saved = { ...record, accessLevel: hasPdf ? "FullText" : "Abstract",
      reviewedPdf: hasPdf ? { fileName: "reviewed.pdf", pageNumber: 4, passage: "A reviewed passage." } : null };
    const updated = { ...withSource, sources: [{ ...saved, hasAuthorByline: true }] };
    const add = vi.spyOn(api, "addAcademicCatalogSource").mockResolvedValue(updated);
    await render({ ...current, sourceCount: 1, sources: [saved] });
    const card = await lookup({ ...article, doi: article.doi!.toUpperCase(), hasAuthorByline: true });
    expect(findButton("Update source").disabled).toBe(false);
    expect(card.textContent).toContain("publisher lists the author names");
    await click("Update source");
    expect(add).toHaveBeenCalledWith("p1", article.doi!.toUpperCase(), article.sourceId, 8, article.confirmationToken);
    await render(updated);
    expect(findButton("Source updated").disabled).toBe(true);
    await lookup({ ...article, hasAuthorByline: true });
    expect(findButton("Already in project").disabled).toBe(true);
    expect(add).toHaveBeenCalledTimes(1);
  });

  it.each(["isRetracted", "needsEditorialReview"] as const)("updates a newly discovered %s warning and keeps a previously saved warning", async flag => {
    const warned = { ...withSource, sources: [{ ...record, [flag]: true }] };
    const add = vi.spyOn(api, "addAcademicCatalogSource").mockResolvedValue(warned);
    await render({ ...current, sources: [record], sourceCount: 1 });
    const card = await lookup({ ...article, [flag]: true });
    expect(card.textContent).toContain("publication warning");
    expect(card.textContent).not.toContain("Check this source");
    await click("Update source");
    await render(warned);
    expect(card.textContent).toContain("Read the screening decision");
    await lookup(article);
    expect(findButton("Already in project").disabled).toBe(true);
    expect(card.textContent).not.toContain("Check this source");
    expect(add).toHaveBeenCalledTimes(1);
  });

  it.each([
    ["ACADEMIC_SOURCE_LIMIT", "Remove a record", "Add to project", true],
    ["ACADEMIC_CATALOG_CHANGED", "match needs to be confirmed again", "Find source again", false],
    ["ACADEMIC_SOURCE_REVIEW_CONFLICT", "project changed", "Find source again", false],
  ] as const)("handles %s on the specific result card", async (code, detail, label, disabled) => {
    vi.spyOn(api, "addAcademicCatalogSource").mockRejectedValue(new ApiError(409, "Conflict", undefined, code));
    await render(current);
    const card = await lookup();
    await click("Add to project");
    expect(card.textContent).toContain(detail);
    expect(card.querySelector("button")?.textContent).toBe(label);
    expect(card.querySelector("button")?.disabled).toBe(disabled);
  });

  it("requires the title and an exact passage from the currently selected PDF page", async () => {
    vi.spyOn(api, "previewAcademicPdf").mockResolvedValue({ fileId: "f", fileName: "study.pdf", bounded: true,
      pages: [{ pageNumber: 1, text: "The first page." }, { pageNumber: 2, text: "The second page has relevant evidence." }] });
    const add = vi.spyOn(api, "addAcademicPdf").mockResolvedValue(project);
    await render();
    await click("Add a PDF");
    const picker = input("PDF file");
    await act(async () => {
      Object.defineProperty(picker, "files", { configurable: true, value: [new File(["test"], "study.pdf")] });
      picker.dispatchEvent(new Event("change", { bubbles: true }));
    });
    await click("Preview PDF");
    expect(host.textContent).toContain("limited portion");
    await enter(input("Source title"), "Research");
    await enter(input("Passage to cite"), "relevant evidence");
    expect(findButton("Add PDF to project").disabled).toBe(true);
    const pages = host.querySelector("select")!;
    await act(async () => { pages.value = "2"; pages.dispatchEvent(new Event("change", { bubbles: true })); });
    expect(input("Passage to cite").value).toBe("");
    await enter(input("Passage to cite"), "relevant evidence");
    await enter(input("Authors"), "Fernández Montero, Ana\nSmith, Alex; Kurdistan Medicines Control Authority؛ Lee, Lin");
    expect(host.textContent).toContain("For a compound surname");
    await click("Add PDF to project");
    expect(add).toHaveBeenCalledWith("p1", expect.objectContaining({ fileId: "f", title: "Research", pageNumber: 2,
      authors: ["Fernández Montero, Ana", "Smith, Alex", "Kurdistan Medicines Control Authority", "Lee, Lin"],
      passage: "relevant evidence", expectedRevision: 8 }));
  });

  it("requires a reviewed abstract passage before adding a source to an existing manuscript", async () => {
    const passage = "They compared reimbursement policies before deciding.";
    const candidate: AcademicCatalogCandidate = {
      sourceId: "S000000000001", title: "A study of market access", authors: ["Researcher"],
      publicationYear: 2025, doi: "10.1000/passage", isbn: null, url: null, sourceType: "article", accessLevel: "Abstract",
      abstractText: passage, confirmationToken: "signed-match",
    };
    const lookup = vi.spyOn(api, "lookupAcademicSource").mockResolvedValue({ candidates: [candidate], partial: false });
    const add = vi.spyOn(api, "addAcademicCatalogSource").mockResolvedValue(project);
    await act(async () => root.render(<AcademicManuscriptSources project={project} busy={false} commit={complete}
      refresh={async () => {}} openChapters={() => {}} language="en" t={t} />));
    await click("Find by title or DOI");
    await enter(host.querySelector("input")!, candidate.title);
    await click("Find source");
    expect(lookup).toHaveBeenCalledWith("p1", candidate.title, 8, expect.any(AbortSignal), true);
    expect(findButton("Save reviewed passage").disabled).toBe(true);
    await enter(host.querySelector("textarea:not([readonly])")!, "Different text");
    expect(findButton("Save reviewed passage").disabled).toBe(true);
    await enter(host.querySelector("textarea:not([readonly])")!, passage);
    await click("Save reviewed passage");
    expect(add).toHaveBeenCalledWith("p1", candidate.title, candidate.sourceId, 8, "signed-match", passage);
    expect(host.textContent).toContain("Available in the chapter editor");
  });

  it("shows a repeated saved research gap once while keeping distinct gaps", async () => {
    const gaps = { ...project, themes: [{ themeId: "g1", statement: "A gap remains.", researchGaps: [" A gap remains. ", "Compare timing."] }] };
    await act(async () => root.render(<AcademicWorkflowOutputs project={gaps} t={t} />));
    expect(host.textContent?.match(/A gap remains\./gu)).toHaveLength(1);
    expect(host.querySelector("li")?.textContent).toBe("Compare timing.");
  });
});
