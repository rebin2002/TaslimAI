export const movieShotTitleLimit = 80;

type ShotName = { title?: string | null; description: string };

// Untitled shots in existing projects get a short preview until a producer names them.
export function movieShotName(shot: ShotName): string {
  if (shot.title?.trim()) return shot.title.trim();
  const description = shot.description.trim().replace(/\s+/gu, " ");
  const characters = Array.from(description);
  if (characters.length <= 40) return description;
  const prefix = characters.slice(0, 40).join("");
  const lastSpace = prefix.lastIndexOf(" ");
  const excerpt = lastSpace >= 20 && characters[40] !== " " ? prefix.slice(0, lastSpace) : prefix;
  return excerpt.trimEnd() + "…";
}

export function movieShotLabel(shot: ShotName & { sequence: number }, shotWord: string): string {
  const number = shotWord + " " + String(shot.sequence).padStart(2, "0");
  const name = movieShotName(shot);
  return name ? number + " – " + name : number;
}
