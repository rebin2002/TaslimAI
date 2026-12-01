import type { ManuscriptSource } from "@/lib/academicManuscriptApi";

const citationToken = /\[\[cite:([A-Za-z0-9_-]{1,64})\]\]/g;
const words = /[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]|(?:(?![\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF])[\p{L}\p{M}\p{N}])+(?:[’'-](?:(?![\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF])[\p{L}\p{M}\p{N}])+)*/gu;
export function manuscriptWords(raw: string): number {
  return (raw.replace(citationToken, " ").match(words) ?? []).length;
}

// Readers see short numbered citation markers. Double the opening bracket for a
// literal marker so loading and saving arbitrary student prose is lossless.
export function displayManuscriptText(raw: string, sources: ManuscriptSource[]): string {
  const numbers = new Map(sources.map((source, i) => [source.id, i + 1]));
  return raw.replaceAll("⟦", "⟦⟦").replace(citationToken, (token, id: string) =>
    numbers.has(id) ? `⟦${numbers.get(id)}⟧` : token);
}
export function storedManuscriptText(display: string, sources: ManuscriptSource[]): string {
  return display.replace(/⟦⟦|⟦(\d+)⟧/g, (marker, number?: string) => {
    if (marker === "⟦⟦") return "⟦";
    const source = sources[Number(number) - 1];
    return source ? `[[cite:${source.id}]]` : marker;
  });
}
