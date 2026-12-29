"use client";
import { SupportLink } from "./SupportLink";

import { DialogueEditor } from "./MovieShotDialogue";
import { cameraContext, cameraSelection } from "@/lib/cameraMoves";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import { soundSummary } from "./movieSoundLabels";
import { useCallback, useEffect, useRef, useState } from "react";
import { Check, CircleCheck, Clapperboard, LoaderCircle, Sparkles } from "lucide-react";
import { request, type GenerationJob, type MovieProject } from "@/lib/api";
import { base, eligible, levels, names, price, resolutions, reviewQuick, timing, usd,
  type Advice, type Menu, type Output, type Quote, type Timing } from "@/lib/movieOutput";
import s from "./MovieOutput.module.css";

export function useMovieOptions() {
  const [menu,setMenu]=useState<Menu|null>(null);
  useEffect(()=>{
    const ctl=new AbortController();
    if (typeof request !== "function") return;
    void request<Menu>(base,{cache:"no-store",signal:ctl.signal}).then(result=>{
      if (!ctl.signal.aborted && Array.isArray(result?.options)) setMenu(result);
    }).catch(()=>{ if (!ctl.signal.aborted) setMenu({managed:false,options:[]}); });
    return ()=>ctl.abort();
  },[]);
  return menu;
}

const pixels = ["SD","HD","Full HD","UHD"];
const descriptions = {Fast:"Low-cost drafts", Standard:"Balance detail and cost", Cinematic:"Realism and motion"};
export function MovieSettings({menu,value,onChange,seconds,ratio,onSeconds,locked=false}:{
  menu:Menu|null;value:Output;onChange:(o:Output)=>void;seconds?:number;ratio:string;onSeconds?:(n:number)=>void;locked?:boolean;
}) {
  const {languagePackId:pack}=useLocale();
  const limit=Math.max(0,...(menu?.options.map(o=>o.maximum)??[]));
  const match=eligible(menu,value,seconds,ratio)[0];
  const allowed=eligible(menu,{},seconds,ratio);
  const sale=seconds && match?.amounts[seconds];
  return <fieldset className={s.settings} disabled={locked}>
    <legend>{seconds===undefined?"Project output defaults":"Video settings"}</legend>
    <div className={s.heading}><strong>{seconds===undefined?"Applies to new shots":seconds+" seconds"}</strong>
      {!onSeconds && <small>Review voices in Dialogue and add effects in Sound.</small>}</div>
    {onSeconds && <div className={s.presets} role="group" aria-label="Duration presets">{[5,10,15,20,30].map(n=>
      <button key={n} type="button" disabled={!value.voiceover && !eligible(menu,{},n,ratio).length} aria-pressed={seconds===n} onClick={()=>onSeconds(n)}>{n}s</button>)}</div>}
    <div className={s.heading}><strong>Native resolution</strong><small>{limit>0 && "Up to "+limit+"s per clip"}</small></div>
    <div className={s.buttons} role="group" aria-label="Native resolution">{resolutions.map((resolution,i)=>
      <button type="button" key={resolution} disabled={!allowed.some(o=>o.resolution===resolution)} aria-pressed={value.resolution===resolution}
        onClick={()=>onChange({...value,resolution})}>{i===3?"4K":resolution} <small>{pixels[i]}</small></button>)}</div>
    <strong>Generation quality</strong>
    <div className={s.levels} role="group" aria-label="Generation quality">{levels.map(quality=>{
      const o=eligible(menu,{...value,quality},seconds,ratio)[0];
      const max=eligible(menu,{quality,resolution:value.resolution},undefined,ratio)[0]?.maximum;
      const amount=seconds && o?.amounts[seconds];
      return <button type="button" key={quality} disabled={!o} aria-pressed={!!o && value.quality===quality}
        onClick={()=>onChange({...value,quality})}><span>{names[quality]}{o && value.quality===quality && <Check size={16}/>}</span>
        <small>{o?descriptions[quality]:max && seconds && seconds>max?"Up to "+max+"s":"Unavailable"}</small>
        {!!amount && <small>{usd(amount)}</small>}</button>;
    })}</div>
    <div aria-live="polite">
      {!menu ? "Checking options…" : !menu.options.length ? <small>Rendering is unavailable. You can still save your plan.</small>
        : !match ? <div className={s.warn}>{!allowed.length?(seconds && limit && (seconds<4 || seconds>limit)?"Choose a duration from 4 to "+limit+" seconds.":"No profile supports these settings. Your duration is unchanged."):
          allowed.some(x=>x.resolution===value.resolution)?"Choose an available quality level to keep this resolution.":"Choose an available resolution."}</div>
        : <div className={s.summary}><CircleCheck size={19}/><div>
          {seconds===undefined?"Project default":"One "+seconds+"-second video"} · {names[value.quality]} · {value.resolution==="2160p"?"4K":value.resolution}
          <small>{ratio} · {soundSummary(pack,value)}{menu?.sceneBased?" · Price confirmed after scene review":sale?" · Estimated "+usd(sale):""}</small>
        </div></div>}
      {menu && onSeconds && value.voiceover && (!menu.managed || !match) ? <small>{inLanguage(pack)(
        "Save the brief to test the dialogue. Video rendering is unavailable with these settings.",
        "احفظ الموجز لتجربة الحوار. إنشاء الفيديو غير متاح بهذه الإعدادات.",
        "پوختەکە پاشەکەوت بکە بۆ تاقیکردنەوەی دیالۆگ. بەم ڕێکخستنانە دروستکردنی ڤیدیۆ بەردەست نییە.",
        "保存简介后即可试录对白。当前设置暂不支持生成视频。"
      )}</small> : menu && !menu.managed && limit>0 && <small>{inLanguage(pack)(
        "You can save these settings for planning only.",
        "يمكنك حفظ هذه الإعدادات للتخطيط فقط.",
        "دەتوانیت ئەم ڕێکخستنانە تەنیا بۆ پلاندانان پاشەکەوت بکەیت.",
        "这些设置仅可保存用于规划。"
      )}</small>}
      {seconds===undefined && <small>Each shot is checked separately. Your total movie length stays unchanged.</small>}
    </div>
  </fieldset>;
}

export function DirectorCheck({input,menu,output,ratio,apply,accept,onAdvice,disabled=false}:{
  input:Timing;menu?:Menu|null;output?:Output;ratio?:string;
  apply?:(seconds:number,prompt:string)=>void;accept?:()=>void;onAdvice?:(answer:Advice)=>void;disabled?:boolean;
}) {
  const [busy,setBusy]=useState(false);
  const [result,setResult]=useState<{key:string;answer?:Advice;kept?:boolean}>();
  const key=JSON.stringify(input);
  const current=result?.key===key ? result : null;
  const advice=current?.answer;
  const different=advice && advice.seconds!==input.seconds;
  const changesAllowed=input.scope==="Full" ? !!advice && advice.seconds<=7200 :
    !!advice && (!!menu ? eligible(menu,output??{},advice.seconds,ratio).length>0 : advice.seconds>=4 && advice.seconds<=30);
  const suggested=advice && menu && !menu.sceneBased && output && ratio && input.scope!=="Full" && price(menu,output,advice.seconds,ratio);
  const original=menu && !menu.sceneBased && output && ratio && input.scope!=="Full" && price(menu,output,input.seconds,ratio);
  async function check() {
    if (busy) return;
    setBusy(true);
    try {
      const answer=await timing(input);
      setResult({key,answer});
      onAdvice?.(answer);
      if (answer.seconds===input.seconds) accept?.();
    } catch { setResult({key}); } finally { setBusy(false); }
  }
  function keep(){setResult({key,kept:true,answer:advice});accept?.();}
  return <fieldset className={s.director} disabled={busy || disabled}>
    <legend>AI Director Check</legend>
    <div className={s.heading}>
      <button type="button" className={s.action} disabled={!input.prompt.trim() || !Number.isInteger(input.seconds) || input.seconds<1} onClick={()=>void check()}>
        {busy?<LoaderCircle size={16}/>:<Sparkles size={16}/>}{busy?"Checking…":current?"Check again":"Check timing"}</button>
      <small>{input.seconds}s · {input.scope==="Full"?"Whole movie":"One clip"}</small>
    </div>
    <div aria-live="polite">
      {!current && <small>Check action, camera movement and dialogue before rendering. No video is generated.</small>}
      {current && !advice && !current.kept && <p className={s.warn}>The timing check is unavailable. You can keep your original directions.</p>}
      {advice && <>
        <strong>{different ? (advice.seconds>input.seconds?"More time recommended":"A shorter version may work")+" · "+advice.seconds+"s":"Timing looks right"}</strong>
        <p dir="auto">{advice.reason}</p>
        {different && !changesAllowed && <small>The suggested duration is unavailable with these settings.</small>}
        {different && !apply && <small>{input.scope==="Quick"?"Use Edit a copy to change this saved brief.":"To revise the approved plan, edit the shot in Scenes before rendering."}</small>}
      </>}
      {current?.kept && <small>Original settings retained.</small>}
    </div>
    {different && advice.rewrite && !current?.kept && <details><summary>Review revised directions for {input.seconds}s</summary>
      <p dir="auto">{advice.rewrite}</p>{apply && <button type="button" onClick={()=>apply(input.seconds,advice.rewrite!)}>Use these directions{original?" · "+original:""}</button>}</details>}
    {!current?.kept && (different || !advice) && <div className={s.row}>
      {different && changesAllowed && apply && <button type="button" className={s.action} onClick={()=>apply(advice.seconds,input.prompt)}>Use {advice.seconds}s{suggested?" · "+suggested:""}</button>}
      {(accept || current) && <button type="button" onClick={keep}>{current?"Keep original":"Skip timing advice"}{original?" · "+original:""}</button>}
    </div>}
  </fieldset>;
}

export function QuickReview({project,started,edit,checked,inline=false}:{inline?:boolean;checked?:boolean;project:MovieProject;started:(job:GenerationJob)=>void;edit?:()=>void}) {
  const output=project.outputSettings;
  const [quote,setQuote]=useState<Quote>();
  const [busy,setBusy]=useState(false);
  const [error,setError]=useState("");
  const [reviewed,setReviewed]=useState(!!checked);
  const menu=useMovieOptions();
  const track=output?.voiceover ? project.scenes[0]?.shots[0] : undefined;
  const [voiceReady,setVoiceReady]=useState(false);
  const [silent,setSilent]=useState(false);
  const onReady=useCallback((ready:boolean)=>{
    setVoiceReady(ready);
    if(!ready)setQuote(undefined);
  },[]);
  // The output menu controls video checkout only. Dialogue has its own quote and confirmation.
  const routable=menu?.managed && output && eligible(menu,output,project.durationSeconds,project.aspectRatio).length>0;
  const available=routable && (output?.voiceover ? voiceReady : silent);
  // Spoken lines have already passed timing validation. Director advice is optional.
  const canQuote=available && (output?.voiceover || reviewed);
  const checkout=useRef<HTMLDivElement>(null);
  useEffect(()=>{
    if (canQuote && output?.voiceover) checkout.current?.scrollIntoView?.({block:"center",behavior:"instant"});
  },[canQuote,output?.voiceover,quote]);
  const {languagePackId:pack}=useLocale();
  const submitting = useRef(false);
  const t = inLanguage(pack);
  async function review(approved?:Quote) {
    if (busy || submitting.current || !canQuote) return;
    submitting.current = true;
    setBusy(true);setError("");
    try {
      const response=await reviewQuick(project.id,approved,!output?.voiceover && silent);
      if ("job" in response) started(response.job);
      else setQuote(response);
    } catch(e) {setError(e instanceof Error?e.message:"Unable to check this video.");setQuote(undefined);}
    finally {submitting.current = false;setBusy(false);}
  }
  const camera=project.guide?.cameraLanguage;
  const director=available && !reviewed && <DirectorCheck input={{workspaceId:project.workspaceId,prompt:project.description,scope:"Quick",
    seconds:project.durationSeconds,language:project.language,context:cameraContext(camera,project.additionalInstructions)}} output={output} menu={menu} ratio={project.aspectRatio}
    disabled={busy} accept={()=>setReviewed(true)}/>;
  return <div className={s.review}>
    {camera && <small>{inLanguage(pack)("Camera movement","حركة الكاميرا","جوڵەی کامێرا","镜头运动")} · {cameraSelection(camera,pack).name} · <bdi>{camera}</bdi></small>}
    {output && <strong>{project.durationSeconds}s · {names[output.quality]} · {output.resolution==="2160p"?"4K":output.resolution} · {soundSummary(pack,output)}</strong>}
    {output && !output.voiceover && <label>
      <input type="checkbox" disabled={busy} checked={silent} onChange={e=>{setSilent(e.target.checked);setQuote(undefined);}}/>{" "}
      {inLanguage(pack)("I want this video without speech, even if my prompt includes dialogue.",
        "أريد الفيديو بدون كلام حتى لو تضمن الوصف حواراً.",
        "تەنانەت ئەگەر لە وەسفەکەمدا دیالۆگ هەبێت، ڤیدیۆکە بەبێ قسە دەوێت.",
        "即使描述包含对白，我也确认视频无需人声。")}
    </label>}
    {output?.voiceover && <>
      <strong>{inLanguage(pack)("Review your dialogue","راجع الحوار","دیالۆگەکەت بپشکنەوە","检查对白")}</strong>
      <small>{inline
        ? t("Brief saved. Listen to each recording, then approve and select it. Editing a copy requires new recordings.",
            "حُفظ الموجز. استمع إلى كل تسجيل ثم اعتمده واختره. يتطلب تعديل نسخة تسجيلات جديدة.",
            "پوختەکە پاشەکەوت کرا. گوێ لە هەر تۆمارێک بگرە، پەسەندی بکە و هەڵیبژێرە. دەستکاری کۆپی پێویستی بە تۆمارکردنی نوێ هەیە.",
            "简介已保存。逐条听完、批准并选用录音。编辑副本需要重新录音。")
        : t("Recordings are priced separately. Listen to each full take, approve it and select it for the video. Editing a copy requires new recordings.","للتسجيلات تكلفة منفصلة. استمع إلى كل تسجيل كاملاً واعتمده واختره للفيديو. تعديل نسخة يتطلب تسجيلات جديدة.","تۆمارکردنی دەنگ نرخی جیاوازی هەیە. بە تەواوی گوێ لە هەر دەنگێک بگرە و پەسەندی بکە و بۆ ڤیدیۆکە هەڵیبژێرە. دەستکاری کۆپی پێویستی بە تۆمارکردنی نوێ هەیە.","录音单独计费。请听完每段录音并批准，再选入视频。编辑副本后需重新录音。")}</small>
      {track ? <fieldset className={s.recording} disabled={busy || !!quote}>
        <DialogueEditor key={track.id} movie={project} shot={track} onReady={onReady} canRecord={!busy && !quote} offerFirstPrice={inline}/>
      </fieldset>
        : <p role="alert">{t("Reopen your saved brief to load the dialogue.","أعد فتح مشروعك لتحميل الحوار.","پڕۆژەکەت دووبارە بکەرەوە بۆ بارکردنی دیالۆگ.","请重新打开项目加载对白。")}</p>}
    </>}
    {!routable && <small>{!menu?"Checking settings…":output?.voiceover?
      t("Video rendering is unavailable with these settings. You can still test and approve dialogue. Voice recordings are charged separately.",
        "إنشاء الفيديو غير متاح بهذه الإعدادات. يمكنك تجربة الحوار واعتماده. تُحسب تكلفة التسجيلات الصوتية بشكل منفصل.",
        "بەم ڕێکخستنانە دروستکردنی ڤیدیۆ بەردەست نییە. دەتوانیت دیالۆگ تاقی بکەیتەوە و پەسەندی بکەیت. تێچووی تۆمارکردنی دەنگ بە جیا هەژمار دەکرێت.",
        "当前设置暂不支持生成视频。你仍可试录并批准对白。录音单独计费。"):
      "Draft saved. This exact output is not available for rendering."}</small>}
    {!output?.voiceover && director}
    {canQuote && <div ref={checkout} className={output?.voiceover ? s.checkout : s.row} aria-live="polite" aria-busy={busy}>
      {quote?<><div><strong>{t("One video · maximum","فيديو واحد · الحد الأقصى","یەک ڤیدیۆ · زۆرترین تێچوو","一个视频 · 费用上限")} <bdi dir="ltr">{usd(quote.maximumUsd)}</bdi></strong>
          <small>{t("Maximum charge for this clip in USD. Voice takes are priced separately.","الحد الأعلى لتكلفة هذا المقطع بالدولار. التسجيلات الصوتية تُحسب بشكل منفصل.","زۆرترین تێچووی ئەم کلیپە بە دۆلار. تۆماری دەنگ بە جیا هەژمار دەکرێت.","此片段的最高费用以美元计。录音单独计费。")} <a href="/account/billing" target="_blank" rel="noreferrer">{t("View balance","عرض الرصيد","بینینی باڵانس","查看余额")}</a></small>
          {quote.scene && <small>{t("Detected scene","المشهد المكتشف","دیمەنی دۆزراوە","识别的场景")} · {quote.scene}</small>}
          {quote.sync && <small>{inLanguage(pack)(
            "Your approved recording will be sent to the video service to guide lip movements. Check timing after rendering.",
            "سنرسل التسجيل المعتمد إلى خدمة الفيديو لمزامنة حركة الشفاه. راجع التوقيت بعد التصيير.",
            "تۆمارە پەسەندکراوەکەت بۆ هاوکاتکردنی جوڵەی لێو دەنێردرێت بۆ خزمەتگوزاریی ڤیدیۆ. دوای ڕێندەرکردن کاتەکە بپشکنەوە.",
            "已确认的录音将发送至视频服务以同步口型。渲染后请检查同步效果。"
          )}</small>}</div>
        <button type="button" className={s.generate} disabled={busy} onClick={()=>void review(quote)}>{t("Confirm paid render","تأكيد إنتاج الفيديو المدفوع","پشتڕاستکردنەوەی ڕێندەری بەرامبەر پارە","确认付费生成")}</button>
        <button type="button" disabled={busy} onClick={()=>setQuote(undefined)}>{t("Cancel","إلغاء","هەڵوەشاندنەوە","取消")}</button></>
        :output?.voiceover ? <>
          <button type="button" className={s.generate} disabled={busy} onClick={()=>void review()}>
            {busy ? <LoaderCircle size={18}/> : <Clapperboard size={18}/>}
            {t("Generate Video","إنشاء الفيديو","دروستکردنی ڤیدیۆ","生成视频")}
          </button>
          <small>{t("Review the price here before you pay. Your selected voices will be used.",
            "راجع السعر هنا قبل الدفع. سنستخدم الأصوات التي اخترتها.",
            "پێش پارەدان لێرە نرخەکە بپشکنە. دەنگە هەڵبژێردراوەکانت بەکاردێن.",
            "付款前在此查看价格。视频将使用所选的配音。")}</small>
        </> :<button type="button" className={s.action} disabled={busy} onClick={()=>void review()}><Clapperboard size={16}/>{t("Review cost","مراجعة التكلفة","پێداچوونەوە بە تێچوو","查看费用")}</button>}
    </div>}
    {output?.voiceover && director && !quote && <details className={s.advice}>
      <summary>{t("AI Director Check (optional)","فحص المخرج الذكي (اختياري)","پشکنینی دەرهێنەری زیرەک (ئارەزوومەندانە)","AI 导演检查（可选）")}</summary>
      {director}
    </details>}
    {edit && <button type="button" disabled={busy} onClick={edit}>{t("Edit a copy","تعديل نسخة","دەستکاری کۆپییەک","编辑副本")}</button>}
    {error && <p role="alert" className={s.warn}>{error} <SupportLink topic="Movie Studio" /></p>}
  </div>;
}
