// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { manuscriptApi, type Manuscript } from "@/lib/academicManuscriptApi";
import { AcademicManuscriptEditor } from "./AcademicManuscriptEditor";
import { displayManuscriptText, manuscriptWords, storedManuscriptText } from "./academicManuscriptText";

const source = {id: "S1", title: "Reviewed publication", label: "Author · 2025"};
const project: Manuscript = {
  projectId: "p", title: "Study", language: "en", revision: 1, targetWords: 20000, wordCount: 1,
  sources: [source], chapters: [
    {id: "intro", heading: "Introduction", targetWords: 2000, text: "Original", wordCount: 1},
    {id: "methods", heading: "Methods", targetWords: 3000, text: "", wordCount: 0},
  ],
};
let root: Root;
let container: HTMLDivElement;
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div"); document.body.appendChild(container); root = createRoot(container);
});
afterEach(() => {
  act(() => root.unmount()); container.remove(); vi.restoreAllMocks(); vi.unstubAllGlobals();
});
function button(name: string) {
  const result = [...container.querySelectorAll("button")].find(b => b.getAttribute("aria-label") === name || b.textContent === name);
  if (!result) throw new Error("Button missing: " + name);
  return result;
}
async function click(name: string) { await act(async () => button(name).click()); }
const body = () => container.querySelector<HTMLTextAreaElement>('textarea[aria-label="Chapter text"]')!;
async function write(value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(body(), value);
    body().dispatchEvent(new Event("input", {bubbles:true}));
  });
}

describe("editable dissertation chapters", () => {
  it("preserves citation identities and counts actual words in multilingual manuscript text", () => {
    const raw = "One-to-one [[cite:S1]] 中文 پەڕە ⟦1⟧";
    const display = displayManuscriptText(raw, [source]);
    expect(display).toBe("One-to-one ⟦1⟧ 中文 پەڕە ⟦⟦1⟧");
    expect(storedManuscriptText(display, [source])).toBe(raw);
    expect(manuscriptWords(raw)).toBe(5);
  });

  it("retains an unsaved chapter on navigation and protects it from a concurrent edit", async () => {
    const updated: Manuscript = {...project, revision: 2, chapters: [
      {...project.chapters[0], text: "Newer remote edit", wordCount: 3}, project.chapters[1],
    ]};
    vi.spyOn(manuscriptApi,"get").mockResolvedValueOnce(project).mockResolvedValue(updated);
    const save = vi.spyOn(manuscriptApi,"save").mockRejectedValueOnce(new ApiError(409, "changed", undefined, "ACADEMIC_MANUSCRIPT_CONFLICT"))
      .mockResolvedValueOnce({...updated, revision: 3, chapters: [
        {...project.chapters[0], text: "My passage [[cite:S1]]", wordCount:2}, project.chapters[1],
      ]});
    const dirty = vi.fn(), revision = vi.fn();
    await act(async () => root.render(<AcademicManuscriptEditor projectId="p" language="en" onDirtyChange={dirty} onRevisionChange={revision}/>));
    await write("My passage ⟦1⟧");
    expect(dirty).toHaveBeenLastCalledWith(true);
    expect(container.querySelector('[role="progressbar"]')?.getAttribute("aria-valuenow")).toBe("2");
    await click("Methods"); await click("Introduction");
    expect(body().value).toBe("My passage ⟦1⟧");
    await click("Save chapter");
    expect(save).toHaveBeenCalledWith("p", "intro", 1, "My passage [[cite:S1]]");
    expect(button("Save chapter").disabled).toBe(true);
    expect(body().value).toBe("My passage ⟦1⟧");
    expect(container.textContent).toContain("Newer remote edit");
    await click("Keep my edits"); await click("Save chapter");
    expect(save).toHaveBeenLastCalledWith("p","intro",2,"My passage [[cite:S1]]");
    expect(dirty).toHaveBeenLastCalledWith(false);
    expect(revision).toHaveBeenLastCalledWith(3);
  });

  it("keeps a failed write editable and retries saving the same chapter", async () => {
    vi.spyOn(manuscriptApi,"get").mockResolvedValue(project);
    const save = vi.spyOn(manuscriptApi,"save").mockRejectedValueOnce(new ApiError(503, "unavailable"))
      .mockResolvedValueOnce({...project, revision: 2, chapters: [
        {...project.chapters[0], text: "My thesis chapter", wordCount: 3}, project.chapters[1],
      ]});
    await act(async () => root.render(<AcademicManuscriptEditor projectId="p" language="en"/>));
    await write("My thesis chapter"); await click("Save chapter");
    expect(container.querySelector('[role="alert"]')?.textContent).toContain("Could not save");
    expect(body().value).toBe("My thesis chapter"); expect(button("Save chapter").disabled).toBe(false);
    await click("Save chapter"); expect(save).toHaveBeenCalledTimes(2);
    expect(button("Save chapter").disabled).toBe(true);
  });

  it("previews a generated passage and its support before the student inserts and saves it", async () => {
    vi.spyOn(manuscriptApi,"get").mockResolvedValueOnce(project).mockResolvedValue({...project, revision: 3});
    vi.spyOn(manuscriptApi,"suggest").mockResolvedValue({revision: 3, text: "New passage. [[cite:S1]]", paragraphs: [
      {text: "New passage.", citationSourceIds: ["S1"], support: [{kind: "reviewed PDF passage", title: source.title, locator: "p. 4", excerpt: "Supporting passage."}]},
    ]});
    const save = vi.spyOn(manuscriptApi,"save").mockResolvedValue({...project, revision: 4});
    await act(async () => root.render(<AcademicManuscriptEditor projectId="p" language="en"/>));
    await click("Draft a passage"); await click("Generate passage");
    expect(body().value).toBe("Original");
    expect(container.textContent).toContain("Supporting passage.");
    expect(save).not.toHaveBeenCalled();
    await click("Add to chapter");
    expect(body().value).toBe("Original\n\nNew passage. ⟦1⟧");
    await click("Save chapter");
    expect(save).toHaveBeenCalledWith("p", "intro", 3, "Original\n\nNew passage. [[cite:S1]]");
  });

  it("uses the selected format, disclosure and saved revision at export", async () => {
    vi.spyOn(manuscriptApi,"get").mockResolvedValue({...project, revision: 4});
    const download = vi.spyOn(manuscriptApi,"download").mockRejectedValue(new Error("Unavailable"));
    await act(async () => root.render(<AcademicManuscriptEditor projectId="p" language="en" view="export"/>));
    const disclosure = container.querySelector<HTMLTextAreaElement>('textarea[aria-label="AI-use disclosure"]')!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, "value")!.set!.call(disclosure, "AI assisted with outlining.");
      disclosure.dispatchEvent(new Event("input", {bubbles:true}));
    });
    await click("Export Word");
    expect(download).toHaveBeenLastCalledWith("p",4,"docx","AI assisted with outlining.",undefined);
    await click("Export PDF");
    expect(download).toHaveBeenLastCalledWith("p",4,"pdf","AI assisted with outlining.",undefined);
  });

  it("does not start another project with draft text or apply a late save to it", async () => {
    let finish!: (v: Manuscript) => void;
    vi.spyOn(manuscriptApi,"get").mockResolvedValueOnce(project).mockResolvedValueOnce({...project, projectId: "q"});
    vi.spyOn(manuscriptApi,"save").mockReturnValue(new Promise(done => {finish = done;}));
    await act(async () => root.render(<AcademicManuscriptEditor projectId="p" language="en"/>));
    await write("Unrelated text"); await click("Save chapter");
    await act(async () => root.render(<AcademicManuscriptEditor projectId="q" language="en"/>));
    await act(async () => finish({...project, revision:4, chapters:[{...project.chapters[0],text:"Private passage"}]}));
    expect(body().value).toBe("Original");
    expect(button("Save chapter").disabled).toBe(true);
  });
});
