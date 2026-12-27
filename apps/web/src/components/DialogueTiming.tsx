"use client";

import { useState } from "react";
import { estimateMs, requiredSeconds, schedule } from "@/lib/dialoguePlan";
import { shortenDialogue, type QuickSpeaker } from "@/lib/movieOutput";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import s from "./MovieEntry.module.css";

export function DialogueTiming({lines, seconds, workspace, limit, edit, extend, full}:{
  lines:QuickSpeaker[]; seconds:number; workspace?:string; limit:number;
  edit:(lines:QuickSpeaker[])=>void; extend:(n:number)=>void; full:()=>void;
}) {
  const t=inLanguage(useLocale().languagePackId);
  const needed=requiredSeconds(lines);
  const short=lines.findIndex(l=>estimateMs(l.text)>l.endMilliseconds-l.startMilliseconds);
  const overlap=lines.some((l,i)=>i>0 && l.startMilliseconds<lines[i-1].endMilliseconds);
  const [busy,setBusy]=useState(false);
  const [proposal,setProposal]=useState<{key:string;lines?:string[]}>();
  const key=JSON.stringify([workspace,lines,seconds]);
  const result=key===proposal?.key?proposal:undefined;
  const next=Math.max(4,needed);
  const tooMany=lines.length>12;
  const tooLong=needed>seconds;
  const extended=needed>limit || tooMany || seconds>limit;
  const adjust=short>=0 || overlap || lines.some(l=>l.endMilliseconds>seconds*1000);
  async function shorten(){
    if(!workspace || busy)return;
    setBusy(true);
    try {setProposal({key,lines:await shortenDialogue(workspace,seconds,lines.map(l=>l.text))});}
    catch {setProposal({key});}
    finally {setBusy(false);}
  }
  if (!needed) return null;
  return <div className={s.timing} data-warning={adjust || extended} aria-live="polite">
    <strong>{tooMany?t("More than 12 lines","أكثر من ١٢ جملة","زیاتر لە ١٢ ڕستە","超过12句"):
      tooLong?t("Dialogue exceeds video duration","الحوار أطول من الفيديو","دیالۆگ لە ڤیدیۆکە درێژترە","对白超出视频时长"):
      adjust?t("Check the line timing","راجع توقيت الجمل","کاتی ڕستەکان بپشکنە","检查台词时间"):
      t("Dialogue timing","توقيت الحوار","کاتی دیالۆگ","对白时长")}</strong>
    <span>{t("Estimated speech","مدة الكلام المقدرة","کاتی خەمڵێنراوی قسە","预计对白")} ≈ {needed}s · {t("Video","الفيديو","ڤیدیۆ","视频")} {seconds}s</span>
    {short>=0 && <small>{lines[short].name || "#"+(short+1)} · {t("Allow about","خصص حوالي","نزیکەی","建议预留")} {(estimateMs(lines[short].text)/1000).toFixed(2)}s</small>}
    <div className={s.row}>
      {tooLong && !extended && <button type="button" onClick={()=>{extend(next);edit(schedule(lines,next));}}>
        {t("Increase duration to","زيادة المدة إلى","زیادکردنی ماوە بۆ","延长至")} {next}s</button>}
      {!tooLong && !tooMany && lines.length>0 && <button type="button" onClick={()=>edit(schedule(lines,seconds))}>
        {t("Space lines automatically","وزّع وقت الجمل تلقائياً","کاتی ڕستەکان خۆکار دابەش بکە","自动分配时间")}</button>}
      {extended && <button type="button" onClick={full}>
        {t("Continue in Full Movie","متابعة في الفيلم الكامل","بەردەوامبە لە فیلمی تەواو","转为完整电影")}</button>}
      {adjust && !tooMany && <button type="button" disabled={busy || !workspace || seconds<4 || seconds>30 || lines.some(l=>!l.text.trim())}
        onClick={()=>void shorten()}>{busy?"…":t("Shorten with AI","اختصر بالذكاء الاصطناعي","بە زیرەکی دەستکرد کورت بکەرەوە","用 AI 缩短")}</button>}
      {(adjust || extended) && <button type="button" onClick={()=>document.getElementById("quick-line-"+Math.max(0,short))?.focus()}>
        {t("Edit manually","تعديل يدوي","دەستکاریی دەستی","手动编辑")}</button>}
    </div>
    {extended && <small>{t("Full Movie saves a longer brief. You decide where to cut.","يحفظ الفيلم الكامل وصفاً أطول. أنت تحدد مكان القطع.","لە فیلمی تەواودا تۆ بڕیار دەدەیت لە کوێ ببڕدرێت.","完整电影会保存更长的故事，由你决定如何分镜。")}</small>}
    {result && (!result.lines ? <small role="alert">{t("No shorter draft available. Your words are unchanged.","تعذّر الاختصار. لم يتغير النص.","کورتکردنەوە بەردەست نییە. دەقەکەت نەگۆڕاوە.","暂无缩短建议，已保留原文。")}</small> :
      <div>
        <strong>{t("Suggested dialogue","الحوار المقترح","دیالۆگی پێشنیارکراو","建议对白")}</strong>
        {result.lines.map((line,i)=><p key={i} dir="auto"><bdi>{lines[i].name}</bdi> · {line}</p>)}
        <div className={s.row}>
          <button type="button" onClick={()=>{edit(schedule(lines.map((l,i)=>({...l,text:result.lines![i]})),seconds));setProposal(undefined);}}>
            {t("Use this draft","استخدم هذه المسودة","ئەم ڕەشنووسە بەکاربهێنە","采用此稿")}</button>
          <button type="button" onClick={()=>setProposal(undefined)}>{t("Keep original","احتفظ بالأصل","ئەسڵەکە بهێڵەوە","保留原文")}</button>
        </div>
      </div>)}
  </div>;
}
