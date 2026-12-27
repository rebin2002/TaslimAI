"use client";

import { useLocale } from "./LocaleProvider";
import { MovieCastVoicePicker } from "./MovieCastVoicePicker";
import { inLanguage } from "./retail/copy";
import { soundLabels, soundMode } from "./movieSoundLabels";
import type { Output, QuickSpeaker } from "@/lib/movieOutput";
import s from "./MovieEntry.module.css";

export function newSpeaker(language: string, seconds: number): QuickSpeaker {
  const code=language.toLowerCase().split("-")[0];
  return {name:"", voice:"", language:({ku:"ckb",kurdish:"ckb",arabic:"ar",english:"en",chinese:"zh"} as Record<string,string>)[code]??code,
    dialect:"",text:"",startMilliseconds:0,endMilliseconds:seconds*1000};
}

export function speakersReady(lines:QuickSpeaker[],seconds:number) {
  return seconds>=4 && seconds<=30 && lines.length>0 && lines.length<=12 && lines.every(l=>
    l.name.trim() && l.text.trim() && l.voice.startsWith("eleven:") && l.language &&
    Number.isInteger(l.startMilliseconds) && Number.isInteger(l.endMilliseconds) &&
    l.startMilliseconds>=0 && l.endMilliseconds>l.startMilliseconds && l.endMilliseconds<=seconds*1000);
}

export function QuickVoices({value,seconds,language,lines,onLines,onChange,locked}:{
 value:Output;seconds:number;language:string;lines:QuickSpeaker[];onLines:(lines:QuickSpeaker[])=>void;
 onChange:(o:Output)=>void;locked:boolean;
}) {
 const {languagePackId}=useLocale();
 const t=inLanguage(languagePackId);
 const mode=soundMode(value);
 const labels=soundLabels(languagePackId);
 return <fieldset className={s.panel} disabled={locked}>
   <legend>{t("Voice & dialogue","الصوت والحوار","دەنگ و دیالۆگ","配音与对白")}</legend>
   <div className={s.tabs}>{Object.entries(labels).map(([key,label])=><button key={key} type="button" aria-pressed={mode===key}
    onClick={()=>{
      if(key==="cast"&&!lines.length)onLines([newSpeaker(language,seconds)]);
      onChange({...value,audio:key==="automatic",voiceover:key==="cast"});
    }}>{label}</button>)}</div>
   {mode==="automatic" && <p>{t(
     "Sound is created with the video. Choose Character voices to preview and approve each line first.",
     "يُنشأ الصوت مع الفيديو. اختر «أصوات الشخصيات» للاستماع إلى كل جملة واعتمادها أولاً.",
     "دەنگ لەگەڵ ڤیدیۆکە دروست دەکرێت. بۆ ئەوەی پێشتر گوێ لە هەر ڕستەیەک بگریت و پەسەندی بکەیت، «دەنگی کەسایەتییەکان» هەڵبژێرە.",
     "声音将随视频一起生成。选择“角色配音”可提前逐句试听并确认。"
   )}</p>}
   {mode==="cast" && <>
     <p>{t("Choose a sample here. Save your brief to review the voice price, record the script and approve the take before video. The final clip uses your recording. Mouth movements may vary.","اختر عينة ثم احفظ الموجز لمراجعة السعر وتسجيل الجملة واعتمادها قبل الفيديو. سيُستخدم التسجيل المعتمد وقد تختلف حركة الشفاه.","نموونەی دەنگ هەڵبژێرە و پوختەکە پاشەکەوت بکە. نرخەکە ببینە و پێش ڤیدیۆ دەنگەکە پەسەند بکە. جوڵەی لێو لەوانەیە جیاواز بێت.","先试听样音。保存后查看录音费用，生成并确认台词，再制作视频。成片使用已确认的录音，口型可能有差异。")}</p>
     {lines.map((line,i)=>{
       const edit=(patch:Partial<QuickSpeaker>)=>onLines(lines.map((l,j)=>j===i?{...l,...patch}:l));
       return <section className={s.line} key={i}>
         <div className={s.row}><strong>{t("Speaker","المتحدث","قسەکەر","角色")} {i+1}</strong>
         {lines.length>1&&<button type="button" onClick={()=>onLines(lines.filter((_,j)=>j!==i))}>{t("Remove","إزالة","سڕینەوە","移除")}</button>}</div>
         <label>{t("Character or narrator","الشخصية أو الراوي","کەسایەتی یان گێڕەرەوە","角色或旁白")}
          <input required dir="auto" maxLength={120} value={line.name} onChange={e=>edit({name:e.target.value})}/></label>
         <MovieCastVoicePicker movieId="quick" elevenOnly value={line.voice} language={line.language} dialect={line.dialect}
           onSpeech={(language,dialect)=>edit({language,dialect})} onChange={voice=>edit({voice})}/>
         <label>{t("Exact spoken words","النص المنطوق حرفياً","دەقی قسەکە","台词原文")}
          <textarea required dir="auto" rows={3} maxLength={1960} value={line.text} onChange={e=>edit({text:e.target.value})}/></label>
         <div className={s.pair}>{(["startMilliseconds","endMilliseconds"] as const).map((key,k)=><label key={key}>
           {k?t("End (s)","النهاية (ث)","کۆتایی (چرکە)","结束（秒）"):t("Start (s)","البداية (ث)","دەستپێک (چرکە)","开始（秒）")}
           <input type="number" required min={0} max={seconds} step="0.001" value={Number.isFinite(line[key])?line[key]/1000:""}
            onChange={e=>edit({[key]:Math.round(e.target.valueAsNumber*1000)})}/></label>)}</div>
         {!(line.startMilliseconds>=0&&line.endMilliseconds<=seconds*1000&&line.endMilliseconds>line.startMilliseconds)&&
          <small role="alert">{t("Keep the line inside the clip.","حدّد وقت الجملة ضمن المقطع.","کاتەکە لە ناو کلیپەکەدا بێت.","请将台词安排在视频时长内。")}</small>}
        </section>;
     })}
     {lines.length<12&&<button type="button" onClick={()=>{
       const end=lines[lines.length-1]?.endMilliseconds??0;
       onLines([...lines,{...newSpeaker(language,seconds),startMilliseconds:end<seconds*1000?end:0}])
     }}>+ {t("Add speaker","إضافة متحدث","زیادکردنی قسەکەر","添加角色")}</button>}
   </>}
 </fieldset>;
}
