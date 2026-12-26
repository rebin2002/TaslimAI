export type CopyLanguage = "en" | "ar" | "ku" | "zh";
export function retailLanguage(pack: string): CopyLanguage {
  return pack === "zh-CN" ? "zh" : pack === "ku" || pack === "ar" ? pack : "en";
}
export function inLanguage(pack: string) {
  const code = retailLanguage(pack);
  return (en: string, ar: string, ku: string, zh: string) =>
    ({ en, ar, ku, zh })[code];
}
export const languages = {
  en: "English",
  ar: "العربية",
  ku: "کوردی",
  zh: "简体中文",
};
export const sampleArt = ["coffee", "pistachio", "mug"] as const;
