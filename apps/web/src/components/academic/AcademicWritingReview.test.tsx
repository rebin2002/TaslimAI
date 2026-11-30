// @vitest-environment jsdom
import { act, useState } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError, api, type AcademicWritingPreview } from "@/lib/api";
import { academicExportMemoryKey } from "@/lib/academicExportApi";
import { createAcademicTranslator } from "./academicStrings";
import { AcademicWritingReview } from "./AcademicWritingReview";

const t = createAcademicTranslator("en");
const preview: AcademicWritingPreview = {
  projectId: "p", reportJobId: "j", revision: 8, mode: "original", previewToken: "p8",
  changes: [{ chapterId: "c", heading: "Methods", blockId: "b", originalText: "Three works were included.",
    humanizedText: "The review included three works.", citationIds: ["S1"] }],
};
const saved = { ...preview, revision: 9, mode: "humanized" as const, previewToken: "p9" };

let container: HTMLDivElement;
let root: Root;
beforeEach(() => {
  vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT", true);
  container = document.createElement("div");
  document.body.appendChild(container);
  root = createRoot(container);
  localStorage.clear();
});
afterEach(() => {
  act(() => root.unmount());
  container.remove();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

const button = (name: string) => {
  const result = [...container.querySelectorAll("button")].find(b => b.textContent === name);
  if (!result) throw new Error(`Missing button ${name}`);
  return result;
};
async function click(name: string) { await act(async () => { button(name).click(); }); }
function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(r => { resolve = r; });
  return { resolve, promise };
}

describe("the Academy report's writing review", () => {
  it("previews exact saved and revised text before saving either version", async () => {
    let serverMode = preview.mode;
    function Report() {
      const [mode, setMode] = useState(serverMode);
      return <AcademicWritingReview projectId="p" reportJobId="j" mode={mode} t={t} onReload={async () => setMode(serverMode)} />;
    }
    vi.spyOn(api, "getAcademicWriting").mockImplementation(async () => serverMode === "original" ? preview : saved);
    const write = vi.spyOn(api, "setAcademicWriting").mockImplementation(async (_, mode) => {
      serverMode = mode;
      return mode === "humanized" ? saved : { ...preview, revision: 10 };
    });
    localStorage.setItem(academicExportMemoryKey("j"), "old");
    localStorage.setItem(academicExportMemoryKey("other"), "keep");
    await act(async () => root.render(<Report />));
    expect(api.getAcademicWriting).not.toHaveBeenCalled();
    await click("Humanize writing");
    expect(container.querySelectorAll("dd")[0].textContent).toBe(preview.changes[0].originalText);
    expect(container.querySelectorAll("dd")[1].textContent).toBe(preview.changes[0].humanizedText);
    expect(container.textContent).toContain("S1");
    await click("Cancel");
    expect(container.querySelector("dd")).toBeNull();
    expect(write).not.toHaveBeenCalled();
    await click("Humanize writing");
    await click("Apply revised writing");
    expect(write).toHaveBeenLastCalledWith("p", "humanized", 8, "p8");
    expect(localStorage.getItem(academicExportMemoryKey("j"))).toBeNull();
    expect(localStorage.getItem(academicExportMemoryKey("other"))).toBe("keep");
    await click("Restore original writing");
    expect(write).toHaveBeenCalledTimes(1);
    await click("Confirm restore");
    expect(write).toHaveBeenLastCalledWith("p", "original", 9, "p9");
    expect(button("Humanize writing")).toBeTruthy();
  });

  it("never submits an outdated preview or shows another report's result after remount", async () => {
    const late = deferred<AcademicWritingPreview>();
    vi.spyOn(api, "getAcademicWriting").mockReturnValueOnce(late.promise).mockResolvedValueOnce(saved);
    const write = vi.spyOn(api, "setAcademicWriting").mockRejectedValue(new ApiError(409, "changed"));
    const reload = vi.fn().mockResolvedValue(undefined);
    const render = (id: string) => act(async () => root.render(
      <AcademicWritingReview key={id} projectId={id} reportJobId="j" mode="original" t={t} onReload={reload} />,
    ));
    await render("old");
    await click("Humanize writing");
    await render("p");
    await act(async () => late.resolve({ ...preview, projectId: "old" }));
    expect(container.querySelector("dd")).toBeNull();
    await click("Humanize writing");
    await click("Confirm restore");
    expect(write).toHaveBeenCalledTimes(1);
    expect(container.querySelector("[role=alert]")?.textContent).toContain("Open a new preview");
    expect(container.querySelector("dd")).toBeNull();
    expect(reload).toHaveBeenCalled();
  });

  it("drops a late successful write from the previous report without refreshing or unlocking the current one", async () => {
    const late = deferred<AcademicWritingPreview>();
    vi.spyOn(api, "getAcademicWriting").mockResolvedValue(preview);
    vi.spyOn(api, "setAcademicWriting").mockReturnValue(late.promise);
    const reload = vi.fn().mockResolvedValue(undefined);
    const busy = vi.fn();
    await act(async () => root.render(<AcademicWritingReview key="p" projectId="p" reportJobId="j"
      mode="original" t={t} onReload={reload} onSavingChange={busy} />));
    await click("Humanize writing");
    await click("Apply revised writing");
    await act(async () => root.render(<AcademicWritingReview key="second" projectId="second" reportJobId="other"
      mode="original" t={t} onReload={reload} onSavingChange={busy} />));
    await act(async () => late.resolve(saved));
    expect(reload).not.toHaveBeenCalled();
    expect(busy.mock.calls).toEqual([[true]]);
    expect(container.textContent).not.toContain("Revised writing saved.");
  });
});
