"use client";

import { Check, Footprints, Mic, VolumeX, Wind } from "lucide-react";
import { useState } from "react";
import type { Output } from "@/lib/movieOutput";
import { useLocale } from "./LocaleProvider";
import { actionLabel, ambienceLabels, soundLabels } from "./movieSoundLabels";
import { inLanguage } from "./retail/copy";
import s from "./MovieEntry.module.css";

type Props = {value:Output; onChange:(next:Output)=>void};

export function fullSound(value:Output):Output {
  // Legacy Full Movie projects included approved voices by default.
  return value.independentSound ? value : {...value,voiceover:true};
}

export function MovieEffects({value,onChange}:Props) {
  const {languagePackId:pack}=useLocale();
  const t=inLanguage(pack);
  const ambient=ambienceLabels(pack);
  const [last,setLast]=useState<NonNullable<Output["ambience"]>>("rain");
  return <>
    <button type="button" aria-pressed={!!value.actionEffects}
      onClick={()=>onChange({...value,actionEffects:!value.actionEffects})}>
      <Footprints size={18} aria-hidden/>{actionLabel(pack)}
      {value.actionEffects && <Check size={18} aria-hidden/>}
    </button>
    <button type="button" aria-pressed={!!value.ambience} onClick={()=>{
      if(value.ambience)setLast(value.ambience);
      onChange({...value,ambience:value.ambience?null:last});
    }}>
      <Wind size={18} aria-hidden/>{t("Environmental sounds","أصوات البيئة","دەنگی ژینگە","环境音")}
      {value.ambience && <Check size={18} aria-hidden/>}
    </button>
    {value.actionEffects && <small>{t(
      "Describe the action and materials in your prompt. Effects follow detected movement in the finished video. Some actions may be missed.",
      "صِف الحركة والمواد في المشهد. تتبع المؤثرات الحركة المكتشفة في الفيديو وقد لا تلتقط كل حركة.",
      "جوڵە و ماددەکان لە وەسفەکەتدا بنووسە. کاریگەرییە دەنگییەکان شوێن جوڵەی دۆزراوە دەکەون، لەوانەیە هەندێک جوڵە دیاری نەکرێت.",
      "请描述动作和材质。音效随成片中检测到的动作播放，部分动作可能无法识别。")}</small>}
    {value.ambience && <label>{t("Background sound","صوت الخلفية","دەنگی پاشبنەما","背景声")}
      <select value={value.ambience} onChange={e=>onChange({...value,ambience:e.target.value as Output["ambience"]})}>
        {Object.entries(ambient).map(([key,label])=><option key={key} value={key}>{label}</option>)}
      </select>
      <small>{t("Soft background sound throughout the clip.","صوت خلفي خفيف طوال المقطع.","دەنگی پاشبنەمای نەرم بە درێژایی کلیپەکە.","整段视频播放轻柔的背景声。")}</small>
    </label>}
  </>;
}

export function MovieSoundLayers({value,onChange}:Props) {
  const {languagePackId:pack}=useLocale();
  const labels=soundLabels(pack);
  const silent=!value.voiceover && !value.actionEffects && !value.ambience;
  return <div className={s.layers}>
    <button type="button" aria-pressed={!!value.voiceover} onClick={()=>onChange({...value,audio:false,voiceover:!value.voiceover})}>
      <Mic size={18} aria-hidden/>{labels.cast}{value.voiceover && <Check size={18} aria-hidden/>}
    </button>
    <MovieEffects value={value} onChange={onChange}/>
    <button className={s.silence} type="button" aria-pressed={silent}
      onClick={()=>onChange({...value,voiceover:false,audio:false,ambience:null,actionEffects:false})}>
      <VolumeX size={16} aria-hidden/>{labels.silent}
    </button>
  </div>;
}
