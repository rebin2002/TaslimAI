import type { Output } from "@/lib/movieOutput";
import { inLanguage } from "./retail/copy";

export function soundMode(output: Output) {
  return output.voiceover ? "cast" : output.audio ? "automatic" : "silent";
}

export function soundLabels(pack: string) {
  const t = inLanguage(pack);
  return {
    silent: t("Silent", "صامت", "بێدەنگ", "静音"),
    automatic: t("Automatic sound", "صوت تلقائي", "دەنگی خۆکار", "自动配声"),
    cast: t("Character voices", "أصوات الشخصيات", "دەنگی کەسایەتییەکان", "角色配音"),
  };
}

export function savedVoiceLabel(pack: string) {
  return inLanguage(pack)("Saved voice", "الصوت المحفوظ", "دەنگی پاشەکەوتکراو", "已保存的声音");
}
