"use client";

import { useLocale } from "./LocaleProvider";
import { MovieCastVoicePicker } from "./MovieCastVoicePicker";
import { inLanguage } from "./retail/copy";
import { editLine, estimateMs, isScriptedVoice, scheduleWithMarks } from "@/lib/dialoguePlan";
import { ambienceLabels, soundLabels, soundMode } from "./movieSoundLabels";
import type { MovieCastVoiceCatalog } from "@/lib/api";
import type { Output, QuickSpeaker } from "@/lib/movieOutput";
import s from "./MovieEntry.module.css";

export function newSpeaker(language: string, seconds: number): QuickSpeaker {
  const code=language.toLowerCase().split("-")[0];
  return {name:"", voice:"", language:({ku:"ckb",kurdish:"ckb",arabic:"ar",english:"en",chinese:"zh"} as Record<string,string>)[code]??code,
    dialect:"",text:"",startMilliseconds:0,endMilliseconds:seconds*1000};
}

export function speakersReady(lines:QuickSpeaker[],seconds:number) {
  return seconds>=4 && seconds<=30 && lines.length>0 && lines.length<=12 && lines.every((l,i)=>
    l.name.trim() && l.text.trim() && isScriptedVoice(l.voice) && l.language &&
    Number.isInteger(l.startMilliseconds) && Number.isInteger(l.endMilliseconds) &&
    l.text.length<=1960 && l.startMilliseconds>=(lines[i-1]?.endMilliseconds??0) &&
    l.endMilliseconds-l.startMilliseconds>=estimateMs(l.text) && l.endMilliseconds<=seconds*1000);
}

export function QuickVoices({value,seconds,language,lines,onLines,onChange,locked,children,catalog}:{
 value:Output;seconds:number;language:string;lines:QuickSpeaker[];onLines:(lines:QuickSpeaker[])=>void;
 onChange:(o:Output)=>void;locked:boolean;children?:React.ReactNode;catalog?:MovieCastVoiceCatalog|null;
}) {
 const {languagePackId}=useLocale();
 const t=inLanguage(languagePackId);
 const mode=soundMode(value);
 const labels=soundLabels(languagePackId);
 const ambient=ambienceLabels(languagePackId);
 return <fieldset className={s.panel} disabled={locked}>
   <legend>{t("Voice & dialogue","الصوت والحوار","دەنگ و دیالۆگ","配音与对白")}</legend>
   <div className={s.tabs}>{Object.entries(labels).map(([key,label])=><button key={key} type="button" aria-pressed={mode===key}
    onClick={()=>{
      if(key==="cast"&&!lines.length)onLines([newSpeaker(language,seconds)]);
      onChange({...value,audio:false,voiceover:key==="cast"});
    }}>{label}</button>)}</div>
   <label className={s.toggle}>
     <input type="checkbox" checked={!!value.ambience} onChange={e=>onChange({...value,ambience:e.target.checked?"rain":null})}/>
     {t("Environmental sounds & effects","أصوات البيئة والمؤثرات","دەنگی ژینگە و کاریگەرییە دەنگییەکان","环境音效")}
   </label>
   {value.ambience && <label>{t("Background sound","صوت الخلفية","دەنگی پاشبنەما","背景声")}
     <select value={value.ambience} onChange={e=>onChange({...value,ambience:e.target.value as Output["ambience"]})}>
       {Object.entries(ambient).map(([key,label])=><option key={key} value={key}>{label}</option>)}
     </select>
     <small>{t("A soft sound underneath the entire clip. No added voices.","صوت خفيف طوال الفيديو بدون أصوات بشرية.","دەنگێکی هێواش بۆ تەواوی کلیپەکە، بەبێ قسە.","整个片段使用轻柔的背景声，不添加人声。")}</small>
   </label>}
   {children}
   {mode==="cast" && <>
     <p>{t("Choose a sample here. Save your brief to review the voice price, record the script and approve the take before video. The final clip uses your recording. Mouth movements may vary.","اختر عينة ثم احفظ الموجز لمراجعة السعر وتسجيل الجملة واعتمادها قبل الفيديو. سيُستخدم التسجيل المعتمد وقد تختلف حركة الشفاه.","نموونەی دەنگ هەڵبژێرە و پوختەکە پاشەکەوت بکە. نرخەکە ببینە و پێش ڤیدیۆ دەنگەکە پەسەند بکە. جوڵەی لێو لەوانەیە جیاواز بێت.","先试听样音。保存后查看录音费用，生成并确认台词，再制作视频。成片使用已确认的录音，口型可能有差异。")}</p>
     {lines.length>12 && <small role="alert">{t(
       "Only the first 12 lines are shown. Shorten the prompt or continue in Full Movie to keep them all.",
       "تظهر أول ١٢ جملة فقط. اختصر الوصف أو تابع في الفيلم الكامل للاحتفاظ بجميع الجمل.",
       "تەنیا ١٢ ڕستەی یەکەم پیشان دەدرێن. بۆ پاراستنی هەموویان لە فیلمی تەواو بەردەوامبە.",
       "仅显示前12句。请缩短描述，或转为完整电影保留全部台词。")}</small>}
     {lines.slice(0,12).map((line,i)=>{
       const edit=(patch:Partial<QuickSpeaker>)=>onLines(editLine(lines,i,patch));
       return <section className={s.line} key={i}>
         <div className={s.row}><strong>{t("Line","الجملة","ڕستە","台词")} {i+1}</strong>
         <button type="button" onClick={()=>{
           if (lines.length===1) onChange({...value,audio:false,voiceover:false});
           onLines(lines.filter((_,j)=>j!==i));
         }}>{t("Remove","إزالة","سڕینەوە","移除")}</button></div>
         <label>{t("Character or narrator","الشخصية أو الراوي","کەسایەتی یان گێڕەرەوە","角色或旁白")}
          <input required dir="auto" maxLength={120} value={line.name} onChange={e=>edit({name:e.target.value})}/></label>
         <MovieCastVoicePicker movieId="quick" sharedCatalog={catalog} scriptedOnly value={line.voice} language={line.language} dialect={line.dialect}
           onSpeech={(language,dialect)=>edit({language,dialect})} onChange={voice=>edit({voice})}/>
         {catalog && !catalog.languages.includes(line.language) && <small role="alert">{t("Choose an available spoken language.","اختر لغة متاحة.","زمانێکی بەردەست هەڵبژێرە.","请选择可用语言。")}</small>}
         <label>{t("Exact spoken words","النص المنطوق حرفياً","دەقی قسەکە","台词原文")}
          <textarea id={"quick-line-"+i} required dir="auto" rows={3} maxLength={1960} value={line.text} onChange={e=>edit({text:e.target.value})}/></label>
         <div className={s.pair}>{(["startMilliseconds","endMilliseconds"] as const).map((key,k)=><label key={key}>
           {k?t("End (s)","النهاية (ث)","کۆتایی (چرکە)","结束（秒）"):t("Start (s)","البداية (ث)","دەستپێک (چرکە)","开始（秒）")}
           <input type="number" required min={0} max={seconds} step="0.001" value={Number.isFinite(line[key])?line[key]/1000:""}
            onChange={e=>edit({[key]:Math.round(e.target.valueAsNumber*1000)})}/></label>)}</div>
         {line.text.trim() && <small>
           {t("Estimated delivery","المدة التقديرية","کاتی خەمڵێنراو","预计时长")} · {(estimateMs(line.text)/1000).toFixed(2)}s
         </small>}
         {i>0 && line.startMilliseconds<lines[i-1].endMilliseconds && <small role="alert">{t("Lines overlap. Adjust the timing.","هناك تداخل في التوقيت.","کاتی ڕستەکان تێکەڵ بووە.","台词时间重叠。")}</small>}
         {line.text.length>1960 && <small role="alert">{t("Shorten this line to 1,960 characters.","اختصر النص إلى ١٩٦٠ حرفاً.","دەقەکە بۆ ١٩٦٠ پیت کورت بکەرەوە.","请缩短至1960字符。")}</small>}
         {!(line.startMilliseconds>=0&&line.endMilliseconds<=seconds*1000&&line.endMilliseconds>line.startMilliseconds)&&
          <small role="alert">{t("Keep the line inside the clip.","حدّد وقت الجملة ضمن المقطع.","کاتەکە لە ناو کلیپەکەدا بێت.","请将台词安排在视频时长内。")}</small>}
        </section>;
     })}
     {lines.length<12&&<button type="button" onClick={()=>{
       onLines(scheduleWithMarks(lines,[...lines,newSpeaker(language,seconds)],seconds))
     }}>+ {t("Add line or speaker","إضافة جملة أو متحدث","زیادکردنی ڕستە یان قسەکەر","添加台词或角色")}</button>}
   </>}
 </fieldset>;
}
