import { describe, expect, it } from "vitest";
import { readShotNotes, writeShotNotes } from "./movieShotNotes";

describe("shot planning notes", () => {
  it("preserves the original text byte-for-byte when updating another field", () => {
    for (const raw of [null, "Keep doors closed.\r\nHold through both knocks.  ", "Production requirements: A\nQuality requirements: B\nSecond line"]) {
      expect(writeShotNotes(readShotNotes(raw), raw)).toBe(raw);
    }
  });

  it("keeps multiline requirements in their own fields through repeated edits", () => {
    const original = "Lift platter\nHold for two knocks";
    const draft = { ...readShotNotes(original), audioDependency: "First knock\nSecond knock" };
    const saved = writeShotNotes(draft, original);
    expect(readShotNotes(saved)).toEqual(draft);
    expect(writeShotNotes(readShotNotes(saved), saved)).toBe(saved);
  });
});
