// The planning API stores these text fields together so older clients can read them.
const noteLabels = {
  productionRequirements: "Production requirements",
  qualityRequirements: "Quality requirements",
  productionComplexity: "Production complexity",
  audioDependency: "Audio / dialogue dependency",
  vfxRequirements: "VFX requirements",
  productionNotes: "Production notes",
} as const;

type NoteKey = keyof typeof noteLabels;
export type ShotNotes = Record<NoteKey, string>;
const keys = Object.keys(noteLabels) as NoteKey[];

export function readShotNotes(raw: string | null): ShotNotes {
  const result: ShotNotes = { productionRequirements: "", qualityRequirements: "", productionComplexity: "", audioDependency: "", vfxRequirements: "", productionNotes: "" };
  let current: NoteKey = "productionRequirements";
  for (const line of (raw ?? "").split(/\r?\n/)) {
    const header = keys.find((key) => line.startsWith(noteLabels[key] + ":"));
    if (header) current = header;
    const content = header ? line.slice(noteLabels[header].length + 1).trimStart() : line;
    result[current] += (result[current] ? "\n" : "") + content;
  }
  return result;
}

export function writeShotNotes(notes: ShotNotes, original: string | null): string | null {
  const previous = readShotNotes(original);
  if (keys.every((key) => notes[key] === previous[key])) return original;
  return keys.filter((key) => notes[key].trim()).map((key) => noteLabels[key] + ": " + notes[key].trim()).join("\n") || null;
}
