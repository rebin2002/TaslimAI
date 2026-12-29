import type { CopyLanguage } from "./copy";
import { templates, type AdTemplate } from "./campaign";
import { palettes, type Poster } from "./poster";

export type Presenter = {
  name: string; dialect: string; voice: string; script: string; look: string;
};
type Translation = Pick<Poster, "headline" | "cta" | "offer" | "dealer"> &
  Pick<Presenter, "dialect" | "voice" | "script">;
export type Draft = {
  poster: Poster; seconds: number; cast: Presenter; by: string;
  template?: AdTemplate;
  translations?: Partial<Record<CopyLanguage, Translation>>;
};

export function switchCopy(work: Draft, language: CopyLanguage) {
  const { poster, cast, template, translations } = work;
  const saved = translations?.[language];
  const { headline, cta, offer, dealer } = poster;
  const { dialect, voice, script } = cast;
  return {
    translations: { ...translations, [poster.language]: { headline, cta, offer, dealer, dialect, voice, script } },
    poster: {
      ...poster, language,
      headline: saved?.headline ?? template?.hook[language] ?? headline,
      cta: saved?.cta ?? template?.cta[language] ?? cta,
      offer: saved?.offer ?? offer, dealer: saved?.dealer ?? dealer,
    },
    cast: { ...cast, dialect: saved?.dialect ?? "", voice: saved?.voice ?? "", script: saved?.script ?? "" },
  };
}

// Only editable fields travel. Media, approvals, quotes and generation IDs never do.
export function saveDraft({poster, seconds, cast, by, template, translations}: Draft) {
  return JSON.stringify({version:"taslim-ad-1", poster, seconds, cast, by, template:template?.id, translations});
}
function field(v: unknown, limit: number) {
  if (typeof v !== "string" || v.length > limit) throw new Error("Invalid draft field");
  return v;
}
function text(v: Translation) {
  return {
    headline:field(v.headline,280), cta:field(v.cta,64), offer:field(v.offer,64), dealer:field(v.dealer,64),
    dialect:field(v.dialect,150), voice:field(v.voice,150), script:field(v.script,1000)
  };
}
export function readDraft(raw: string): Draft {
  const data = JSON.parse(raw);
  const {poster:p, cast, seconds} = data;
  const langs = ["en","ar","ku","zh"] as const;
  const template = templates.find((item) => item.id === data.template);
  if (data.version !== "taslim-ad-1" || !langs.includes(p.language) ||
      !["9:16","16:9","1:1"].includes(p.ratio) || !palettes.some(([color]) => color === p.color) ||
      ![5,10,15,20,30].includes(seconds) || (data.template !== undefined && !template))
    throw new Error("Unknown campaign draft");
  const translations: Draft["translations"] = {};
  for (const key of langs) if (data.translations?.[key]) translations[key] = text(data.translations[key]);
  const {headline,cta,offer,dealer,dialect,voice,script} = text({
    headline:p.headline, cta:p.cta, offer:p.offer, dealer:p.dealer, dialect:cast.dialect, voice:cast.voice, script:cast.script
  });
  return {
    poster:{headline,cta,offer,dealer,product:field(p.product,120),ratio:p.ratio,language:p.language,color:p.color},
    cast:{dialect,voice,script,name:field(cast.name,150),look:field(cast.look,150)},
    seconds, template, translations, by:field(data.by,80)
  };
}
