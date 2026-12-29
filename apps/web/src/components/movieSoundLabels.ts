import type { Output } from "@/lib/movieOutput";
import { inLanguage } from "./retail/copy";

export function soundMode(output: Output) {
  return output.voiceover ? "cast" : "silent";
}

export function soundLabels(pack: string) {
  const t = inLanguage(pack);
  return {
    silent: t("Silent", "صامت", "بێدەنگ", "静音"),
    cast: t("Character voices", "أصوات الشخصيات", "دەنگی کەسایەتییەکان", "角色配音"),
  };
}

export function savedVoiceLabel(pack: string) {
  return inLanguage(pack)("Saved voice", "الصوت المحفوظ", "دەنگی پاشەکەوتکراو", "已保存的声音");
}

export function ambienceLabels(pack: string) {
  const t=inLanguage(pack);
  return {
    rain:t("Rain","مطر","باران","雨声"),
    wind:t("Wind","رياح","با","风声"),
    street:t("Street hum","ضجيج الشارع","دەنگی شەقام","街道声"),
    room:t("Room tone","صوت الغرفة","دەنگی ژوور","室内底噪"),
  };
}

export function actionLabel(pack:string) {
  return inLanguage(pack)("Action sound effects","مؤثرات الحركة","کاریگەرییە دەنگییەکانی جوڵە","动作音效");
}

export function soundSummary(pack:string, output:Output) {
  const ambient=output.ambience && ambienceLabels(pack)[output.ambience];
  return [output.voiceover && soundLabels(pack).cast, output.actionEffects && actionLabel(pack), ambient]
    .filter(Boolean).join(" · ") || soundLabels(pack).silent;
}
