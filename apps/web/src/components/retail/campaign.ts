import { eligible, type Menu } from "@/lib/movieOutput";
import type { CopyLanguage } from "./copy";
import type { ProductAdFormat } from "../ProductAdInputWizard";
import original from "./templates.json";
import iraq from "./iraqTemplates.json";

export const templates = [...original, ...iraq];

export function campaignRatio(format?: ProductAdFormat) {
  if (format === "square") return "1:1";
  return format === "landscape" ? "16:9" : "9:16";
}

export type AdTemplate = (typeof templates)[number];
export function findAds(
  lang: CopyLanguage,
  query: string,
  group: string,
  ratio: string,
  duration: string,
) {
  const term = query.trim().toLowerCase();
  return templates.filter(
    (item) =>
      (!group || item.group === group) &&
      (!ratio || item.ratio === ratio) &&
      (!duration || item.seconds === Number(duration)) &&
      [item.id, item.title, item.hook[lang], item.cta[lang]].some((v) =>
        v.toLowerCase().includes(term),
      ),
  );
}
export function choices(menu: Menu | null, seconds: number, ratio: string) {
  return eligible(menu, {}, seconds, ratio).filter(
    (row) => Number.isFinite(row.amounts[seconds]) && row.amounts[seconds] > 0,
  );
}
