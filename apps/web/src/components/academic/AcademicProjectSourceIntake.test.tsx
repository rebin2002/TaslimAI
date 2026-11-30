// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { api, type AcademicProjectDto } from "@/lib/api";
import { AcademicProjectSourceIntake } from "./AcademicProjectSourceIntake";
import { AcademicWorkflowOutputs } from "./AcademicWorkflowReview";
import { createAcademicTranslator } from "./academicStrings";

const t = createAcademicTranslator("en");
const project = {
  project: { projectId: "p1", revision: 8 }, stages: [],
  pendingApproval: { kind: "Synthesis" }, canEditSources: true,
} as unknown as AcademicProjectDto;
const complete = async (send: () => Promise<AcademicProjectDto>) => { await send(); };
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
const render = async () => act(async () => root.render(
  <AcademicProjectSourceIntake project={project} busy={false} commit={complete} onConflict={vi.fn()} t={t} />,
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
    expect(add).toHaveBeenCalledWith("p1", "10.1234/work", "id", 8);
    await click("Review source selection again");
    expect(reopen).toHaveBeenCalledWith("p1", 8);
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
    await click("Add PDF to project");
    expect(add).toHaveBeenCalledWith("p1", expect.objectContaining({ fileId: "f", title: "Research", pageNumber: 2,
      passage: "relevant evidence", expectedRevision: 8 }));
  });

  it("shows a repeated saved research gap once while keeping distinct gaps", async () => {
    const gaps = { ...project, themes: [{ themeId: "g1", statement: "A gap remains.", researchGaps: [" A gap remains. ", "Compare timing."] }] };
    await act(async () => root.render(<AcademicWorkflowOutputs project={gaps} t={t} />));
    expect(host.textContent?.match(/A gap remains\./gu)).toHaveLength(1);
    expect(host.querySelector("li")?.textContent).toBe("Compare timing.");
  });
});
