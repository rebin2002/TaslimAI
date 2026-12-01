import { afterEach, describe, expect, it, vi } from "vitest";
import { manuscriptApi, type Manuscript } from "@/lib/academicManuscriptApi";
import { draftChapterToTarget } from "./draftChapterToTarget";

function manuscript(text = "", wordCount = 0, revision = 1): Manuscript {
  return { projectId: "p1", title: "A study", language: "en", sources: [], targetWords: 5, wordCount, revision,
    chapters: [{ id: "intro", heading: "Introduction", targetWords: 5, text, wordCount }] };
}

afterEach(() => vi.restoreAllMocks());

describe("draft to chapter target", () => {
  it("uses each returned revision and saves exactly the accepted text before requesting more", async () => {
    const first = "First paragraph.";
    const final = first + "\n\nA second paragraph.";
    const suggest = vi.spyOn(manuscriptApi, "suggest")
      .mockResolvedValueOnce({revision: 3, text: first, paragraphs: []})
      .mockResolvedValueOnce({revision: 6, text: "First paragraph.\n\nA second paragraph.", paragraphs: []});
    const save = vi.spyOn(manuscriptApi, "save")
      .mockResolvedValueOnce(manuscript(first, 2, 4)).mockResolvedValueOnce(manuscript(final, 5, 7));
    const onSaved = vi.fn();
    expect(await draftChapterToTarget({manuscript:manuscript(), chapterId:"intro", signal:new AbortController().signal, onSaved})).toBe("target");
    expect(suggest.mock.calls.map(([, , input]) => input.expectedRevision)).toEqual([1, 4]);
    expect(save.mock.calls.map(([, , revision, text]) => [revision, text])).toEqual([[3, first], [6, final]]);
    expect(onSaved.mock.calls.map(([saved]) => saved.wordCount)).toEqual([2, 5]);
  });

  it("keeps the saved chapter when the model repeats the existing passage or the student stops", async () => {
    const doc = manuscript("Existing passage.", 2, 4);
    const suggest = vi.spyOn(manuscriptApi, "suggest").mockResolvedValue({revision: 6, text: "Existing passage!", paragraphs: []});
    const save = vi.spyOn(manuscriptApi, "save");
    const stop = new AbortController();
    const input = {manuscript:doc, chapterId:"intro", signal:stop.signal, onSaved:vi.fn()};
    expect(await draftChapterToTarget(input)).toBe("no-progress");
    expect(input.onSaved).toHaveBeenCalledWith({...doc, revision:6});
    stop.abort();
    expect(await draftChapterToTarget(input)).toBe("stopped");
    expect(suggest).toHaveBeenCalledTimes(1);
    expect(save).not.toHaveBeenCalled();
  });
});
