"use client";

import { useEffect, useId, useRef, useState } from "react";
import { ChevronDown, Download, FileVideo, Film, LoaderCircle, Scissors, Upload } from "lucide-react";
import { api, ApiError, request, sendVideoTool, type Asset } from "@/lib/api";
import { API_URL, assetFileUrl } from "@/lib/apiBase";
import { useLocale } from "../LocaleProvider";
import { inLanguage } from "../retail/copy";
import { base, chargeable, cropBox, enabled, generative, initial, limit, toolsFor,
  type Availability, type Quote, type Run, type Tool } from "./videoEditorTools";
import s from "./VideoEditor.module.css";

type Props = {workspaceId:string; assetId?:string};
type Source = {blob:Blob; name:string};
type Metadata = {w:number; h:number; seconds:number};

export default function VideoEditor(props:Props) {
  const t=inLanguage(useLocale().languagePackId);
  const [open,setOpen]=useState(false);
  const [loaded,setLoaded]=useState(false);
  const id=useId();
  return <section className={s.editor}>
    <button type="button" className={s.opener} aria-controls={id} aria-expanded={open}
      onClick={()=>{setLoaded(true);setOpen(!open);}}>
      <Scissors size={20}/><strong>{props.assetId ? t("Edit this video","تعديل هذا الفيديو","دەستکاری ئەم ڤیدیۆیە","编辑此视频"):
        t("Video editing tools","أدوات تعديل الفيديو","ئامرازەکانی دەستکاری ڤیدیۆ","视频编辑工具")}</strong>
      <ChevronDown size={18}/>
    </button>
    <div id={id} hidden={!open}>{loaded && <EditorBody key={props.workspaceId+props.assetId} {...props} active={open}/>}</div>
  </section>;
}

function useRelease(url?:string) {
  useEffect(()=>()=>{ if(url)URL.revokeObjectURL(url); },[url]);
}

const pending=(row:Run)=>row.phase!=="ready" && row.phase!=="failed";
const money=(value:number)=>"$"+Number(value.toFixed(4));
export function EditorBody({workspaceId,assetId,active}:Props & {active:boolean}) {
  const {languagePackId}=useLocale();
  const t=inLanguage(languagePackId);
  const tools=toolsFor(languagePackId);
  const [availability,setAvailability]=useState<Availability>();
  const [tool,setTool]=useState<Tool>("reframe");
  const [value,setValue]=useState(initial.reframe);
  const [offset,setOffset]=useState(50);
  const [prompt,setPrompt]=useState("");
  const [extra,setExtra]=useState(5);
  const [library,setLibrary]=useState<Asset[]>([]);
  const [asset,setAsset]=useState(assetId??"");
  const [source,setSource]=useState<Source & {url:string}>();
  const [meta,setMeta]=useState<Metadata>();
  const [quote,setQuote]=useState<Quote>();
  const [history,setHistory]=useState<Run[]>([]);
  const [showHistory,setShowHistory]=useState(false);
  const [refresh,setRefresh]=useState(0);
  const [error,setError]=useState("");
  const [busy,setBusy]=useState(false);
  const [result,setResult]=useState<{tool:Tool; blob?:Blob; id?:string; url?:string}>();
  const [original,setOriginal]=useState(false);
  const upload=useRef<HTMLInputElement>(null);
  const video=useRef<HTMLVideoElement>(null);
  const working=useRef<AbortController|null>(null);
  const inputUrl=source?.url;
  const outputUrl=result?.url;
  useRelease(inputUrl);
  useRelease(outputUrl);
  const output=result?.id ? API_URL+base+"/"+result.id : outputUrl;
  const showOutput=!!output && !original;
  const paid=chargeable(tool,value);
  const ai=generative(tool);
  const invalid=t("Use an SDR MP4 up to 1080p, 30 seconds and 24 MB.","استخدم فيديو MP4 بنطاق SDR حتى 1080p و30 ثانية و24 ميجابايت.","ڤیدیۆی MP4 بە SDR تا 1080p و ٣٠ چرکە و ٢٤ مێگابایت بەکاربهێنە.","请使用不超过 1080p、30 秒和 24 MB 的 SDR MP4。");
  const failed=t("Couldn’t load the video tools. Reopen Movie Studio to try again.","تعذر تحميل الأدوات. أعد فتح الاستوديو.","ئامرازەکان بارنەبوون. ستۆدیۆکە دووبارە بکەوە.","无法加载工具，请重新打开工作室。");
  const fileError=t("Couldn’t open this clip. Choose another file.","تعذر فتح الفيديو. اختر ملفاً آخر.","ڤیدیۆکە نەکرایەوە. فایلێکی تر هەڵبژێرە.","无法打开视频，请选择其他文件。");

  useEffect(()=>{
    const controller=new AbortController();
    const {signal}=controller;
    void request<Availability>(base,{signal}).then(a=>{if(!signal.aborted)setAvailability(a);})
      .catch(()=>{if(!signal.aborted)setError(failed);});
    void api.listAssets(workspaceId,{assetType:"video",pageSize:50}).then(({items})=>{
      if(!signal.aborted)setLibrary(items.filter(a=>a.workspaceId===workspaceId && a.status==="Active" &&
        a.hasFile && a.assetType==="video" && a.mimeType==="video/mp4" && (a.fileSizeBytes??0)<=limit));
    }).catch(()=>{ /* Upload stays available when the asset library is offline. */ });
    return ()=>{controller.abort(); working.current?.abort();};
  },[workspaceId,failed]);

  useEffect(()=>{
    if(!asset)return;
    const c=new AbortController();
    void (async()=>{
      const item=await api.getAsset(asset);
      if(c.signal.aborted)return;
      if(item.workspaceId!==workspaceId || item.status!=="Active" || !item.hasFile || item.assetType!=="video" ||
        item.mimeType!=="video/mp4" || !item.fileSizeBytes || item.fileSizeBytes>limit) throw new Error();
      const response=await fetch(assetFileUrl(item.id,true),{signal:c.signal,credentials:"include",cache:"no-store"});
      if(!response.ok)throw new Error();
      const blob=await response.blob();
      if(blob.size!==item.fileSizeBytes)throw new Error();
      if(!c.signal.aborted)setSource({blob,name:item.name,url:URL.createObjectURL(blob)});
    })().catch(()=>{if(!c.signal.aborted)setError(fileError+" "+invalid);});
    return ()=>c.abort();
  },[asset,workspaceId,fileError,invalid]);

  useEffect(()=>{
    if(!active)video.current?.pause();
    if(!availability?.owner || !active)return;
    const c=new AbortController();
    let timer=0;
    async function read() {
      try {
        const items=await request<Run[]>(base+"/history",{signal:c.signal,cache:"no-store"});
        if(c.signal.aborted)return;
        setHistory(items);
        if(items.some(pending))timer=window.setTimeout(read,12000);
      } catch { if(!c.signal.aborted)setError(failed); }
    }
    void read();
    return ()=>{c.abort();window.clearTimeout(timer);};
  },[availability?.owner,active,refresh,failed]);

  function change() {
    setError("");setQuote(undefined);setOriginal(false);setResult(undefined);
  }
  function replace(next?:Source,id="") {
    change();setMeta(undefined);setSource(next && {...next,url:URL.createObjectURL(next.blob)});setAsset(id);
  }
  function pick(next:Tool) {
    if(tool===next)return;
    change();setTool(next);setOffset(50);setPrompt("");setExtra(5);
    setValue(next==="upscale" && meta && Math.min(meta.w,meta.h)>=1080 ? "2160" : initial[next]);
  }
  const choices:Record<Tool,string[]>={
    edit:["standard","pro"],extend:["standard","pro"],reframe:["9:16","1:1","4:5","4:3","16:9"],
    upscale:["1080","2160"],remove:["green","blue",...(availability?.owner?["person"]:[])],
    fps:["30","48","60"],hdr:["hlg"],depth:["relative"]
  };
  const labels:Record<string,string>={
    standard:t("Standard","قياسي","ستاندارد","标准"),pro:t("Pro","احترافي","پیشەیی","专业"),
    green:t("Green screen","خلفية خضراء","پاشبنەمای سەوز","绿幕"),blue:t("Blue screen","خلفية زرقاء","پاشبنەمای شین","蓝幕"),
    person:t("People · AI","أشخاص · ذكاء اصطناعي","کەسان · AI","人物 · AI"),
    "1080":"1080p","2160":"4K UHD","30":"30 FPS","48":"48 FPS","60":"60 FPS"
  };
  const eligible=!!availability && enabled(tool,value,availability);
  const ratioOk=meta && Math.max(meta.w,meta.h)*9===Math.min(meta.w,meta.h)*16 && Math.min(meta.w,meta.h)>=480;
  const allowed=!!source && !!meta && eligible && (!ai || (prompt.trim().length>0 && ratioOk && meta.seconds>=4 && meta.seconds<=30)) &&
    (tool!=="upscale" || Math.min(meta.w,meta.h)<Number(value));
  const spec=t("4–30s · 16:9 or 9:16 · 480p or higher · 720p output","٤–٣٠ ثانية · 16:9 أو 9:16 · من 480p · الناتج 720p","٤–٣٠ چرکە · 16:9 یان 9:16 · 480p یان زیاتر · دەرئەنجام 720p","4–30 秒 · 16:9 或 9:16 · 最低 480p · 输出 720p");
  async function run(){
    if(!source || !allowed || working.current)return;
    const c=new AbortController();
    working.current=c;setBusy(true);setError("");
    const form=new FormData();
    form.set("clip",source.blob,"source.mp4");
    form.set("tool",tool);form.set("value",value);form.set("offset",String(offset));
    if(ai)form.set("prompt",prompt.trim());
    if(tool==="extend")form.set("extraSeconds",String(extra));
    try {
      if(!paid) {
        const blob=await sendVideoTool<Blob>("export",form,c.signal);
        if(c.signal.aborted)return;
        setResult({tool,blob,url:URL.createObjectURL(blob)});setOriginal(false);
      } else if(!quote) {
        setQuote(await sendVideoTool<Quote>("quote",form,c.signal));
      } else {
        form.set("token",quote.token);form.set("confirmPaid","true");
        await sendVideoTool("run",form,c.signal);
        setQuote(undefined);setShowHistory(true);setRefresh(v=>v+1);
      }
    } catch(e){
      if(c.signal.aborted)return;
      const status=e instanceof ApiError ? e.status : 0;
      if(quote) {
        setRefresh(v=>v+1);
        if(status===400 || status===409)setQuote(undefined);
        setError(t("Check recent edits before requesting a new quote. This attempt was not automatically repeated.","راجع التعديلات الأخيرة قبل طلب سعر جديد. لم نكرر المحاولة تلقائياً.","پێش نرخی نوێ دوایین دەستکارییەکان بپشکنە. هەوڵەکە خۆکارانە دووبارە نەکرایەوە.","请先查看最近编辑，再重新询价。系统未自动重试。"));
      } else setError(status===429 ? t("Editor busy. Try again shortly.","المحرر مشغول. حاول بعد قليل.","دەستکاریکەر سەرقاڵە. دووبارە هەوڵ بدە.","编辑器繁忙，请稍后重试。"):
        status===409 ? t("Check the owner budget and tool settings.","تحقق من ميزانية المالك وإعدادات الأداة.","بودجەی خاوەن و ڕێکخستنەکان بپشکنە.","请检查预算和工具设置。"):
        t("Try a shorter clip or a different output setting.","جرّب فيديو أقصر أو إعداداً آخر.","ڤیدیۆیەکی کورتتر یان ڕێکخستنێکی تر تاقی بکەوە.","请缩短视频或更改输出设置。")+" "+invalid);
    } finally {working.current=null;setBusy(false);}
  }

  const take=t("Original","الأصل","ڕەسەن","原片");
  const save=t("Download","تحميل","داگرتن","下载");
  const resultName=result ? "Taslim-"+result.tool+(result.tool==="remove"?".webm":".mp4") : "";
  const title=t("Editing tools","أدوات التعديل","ئامرازەکان","编辑工具");
  const importLabel=t("Choose video","اختر فيديو","ڤیدیۆ هەڵبژێرە","选择视频");
  const current=tools[tool];
  return <div className={s.body}>
    <div className={s.rail} role="group" aria-label={title}>
      {(Object.keys(tools) as Tool[]).filter(k=>availability?.owner || !chargeable(k,initial[k])).map(k=>{
        const item=tools[k];
        return <button key={k} type="button" disabled={busy} aria-pressed={tool===k} onClick={()=>pick(k)}>
          <item.icon size={18}/><span>{item.name}</span>
        </button>;
      })}
    </div>
    <div className={s.work}>
      <div className={s.bar}>
        <input type="file" hidden ref={upload} accept="video/mp4,.mp4" aria-label={importLabel} onChange={e=>{
          const file=e.target.files?.[0];e.target.value="";
          if(!file)return;
          if(!file.size || file.size>limit || !/\.mp4$/i.test(file.name)){replace();setError(invalid);return;}
          replace({blob:file,name:file.name});
        }}/>
        <button disabled={busy} type="button" onClick={()=>upload.current?.click()}><Upload size={16}/>{importLabel}</button>
        {!!library.length && <select aria-label={t("My videos","فيديوهاتي","ڤیدیۆکانم","我的视频")} value={asset} disabled={busy}
          onChange={e=>replace(undefined,e.target.value)}>
          <option value="">{t("My videos","فيديوهاتي","ڤیدیۆکانم","我的视频")}</option>
          {library.map(item=><option value={item.id} key={item.id}>{item.name}</option>)}
        </select>}
      </div>
      <div className={s.stage}>
        {inputUrl || showOutput ? <div className={s.screen}>
          <video controls playsInline ref={video} key={showOutput?output:inputUrl} src={showOutput?output:inputUrl} preload="metadata"
            aria-label={showOutput&&result?tools[result.tool].name:take}
            onError={()=>{if(!showOutput)setMeta(undefined);setError(showOutput?
              t("Download to play this format.","حمّل الملف لتشغيل هذه الصيغة.","بۆ لێدانی ئەم جۆرە فایلە دایبگرە.","请下载后播放此格式。"):fileError);}}
            onLoadedMetadata={e=>{
              if(showOutput)return;
              const {videoWidth:w,videoHeight:h,duration:seconds}=e.currentTarget;
              if(!Number.isFinite(seconds)||seconds<=0||seconds>30.5||!w||!h||Math.max(w,h)>1920||Math.min(w,h)>1080){
                setMeta(undefined);setError(invalid);return;
              }
              setMeta({w,h,seconds});
              if(tool==="upscale" && Math.min(w,h)>=1080)setValue("2160");
            }}/>
          {!showOutput && meta && tool==="reframe" && <div aria-hidden="true" className={s.crop} style={cropBox(meta.w,meta.h,value,offset)}/>}
        </div>:<button type="button" onClick={()=>upload.current?.click()} disabled={busy} className={s.empty}>
          <FileVideo size={36}/><strong>{importLabel}</strong><small>{invalid}</small></button>}
      </div>
      {source && <small className={s.caption}><bdi>{source.name}</bdi>{meta && <bdi>{meta.w} × {meta.h} · {meta.seconds.toFixed(1)}s</bdi>}</small>}
      {result && output && <div className={s.bar}>
        {inputUrl && <button type="button" onClick={()=>setOriginal(!original)}>{original?tools[result.tool].name:take}</button>}
        <a download={resultName} href={output}><Download size={16}/>{save} · {tools[result.tool].name}</a>
        {result.blob && result.tool!=="remove" && result.tool!=="hdr" && result.tool!=="upscale" && result.blob.size<=limit &&
          <button type="button" disabled={busy} onClick={()=>replace({name:resultName,blob:result.blob!})}>
            <Film size={16}/>{t("Use this copy","استخدم النسخة","ئەم کۆپییە بەکاربهێنە","使用副本")}</button>}
      </div>}
      <h3>{current.name}</h3><p>{current.hint}</p>
      <fieldset disabled={busy} className={s.controls}>
        <legend className="sr-only">{current.name}</legend>
        {choices[tool].length>1 && <div className={s.pills}>
          {choices[tool].map(choice=><button type="button" key={choice} aria-pressed={choice===value}
            disabled={tool==="upscale" && !!meta && meta.w>=Number(choice) && meta.h>=Number(choice)}
            onClick={()=>{change();setValue(choice);}}><bdi>{labels[choice]??choice}</bdi></button>)}
        </div>}
        {tool==="reframe" && <label>{t("Crop position","موضع القص","شوێنی بڕین","裁切位置")} · {offset}%
          <input dir="ltr" type="range" min={0} max={100} value={offset} onChange={e=>{change();setOffset(Number(e.target.value));}}/>
        </label>}
        {ai && <>
          {tool==="extend" && <div className={s.pills}>{[5,10,15].map(n=><button type="button" key={n}
            aria-pressed={n===extra} onClick={()=>{change();setExtra(n);}}>+{n}s</button>)}</div>}
          <label>{tool==="extend"?t("What happens next?","ماذا يحدث بعد ذلك؟","دوای ئەوە چی ڕوودەدات؟","接下来会发生什么？"):
            t("What should change?","ما الذي تريد تغييره؟","چی بگۆڕدرێت؟","要修改什么？")}
            <textarea dir="auto" value={prompt} rows={3} maxLength={2000} onChange={e=>{change();setPrompt(e.target.value);}}/>
          </label><small>{spec}</small>
        </>}
        {paid && <small>{t("Owner preview · Only the silent picture goes to the processing provider after confirmation. Use footage you have permission to process.",
          "معاينة المالك · نرسل الصورة الصامتة فقط إلى مزود المعالجة بعد التأكيد. استخدم مواداً تملك إذناً بمعالجتها.",
          "پێشبینینی خاوەن · تەنیا وێنەی بێدەنگ دوای پشتڕاستکردنەوە بۆ دابینکەر دەنێردرێت. تەنیا ڤیدیۆی ڕێگەپێدراو بەکاربهێنە.",
          "所有者预览 · 确认后仅向服务商发送无声画面。请使用获准处理的素材。")}</small>}
        {availability && !eligible && <p role="status">{t("This tool is unavailable in the current setup.","هذه الأداة غير متاحة بالإعدادات الحالية.","ئەم ئامرازە لە ڕێکخستنی ئێستا بەردەست نییە.","当前配置未启用此工具。")}</p>}
        {quote && <div className={s.quote}>
          <strong>{t("Estimated cost","الكلفة المقدرة","تێچووی خەمڵێنراو","预计费用")} <bdi>{money(quote.estimate)}</bdi></strong>
          <span>{t("Test budget reserved on approval","حجز من ميزانية الاختبار عند التأكيد","لە بودجەی تاقیکردنەوە دەگیرێت","确认后预留测试预算")} <bdi>{money(quote.reserve)}</bdi></span>
          <button type="button" onClick={()=>setQuote(undefined)}>{t("Cancel","إلغاء","هەڵوەشاندنەوە","取消")}</button>
        </div>}
        <button type="button" className={s.submit} disabled={!allowed} onClick={()=>void run()}>
          {busy?<><LoaderCircle size={18}/>{t("Processing…","جارٍ التنفيذ…","خەریکی جێبەجێکردن…","处理中…")}</>:quote?
            t("Confirm paid test","تأكيد الاختبار المدفوع","تاقیکردنەوەی بەرامبەر پارە پشتڕاست بکەوە","确认付费测试"):
            paid?t("Review price","مراجعة السعر","پێداچوونەوەی نرخ","查看价格"):
            t("Export a copy","تصدير نسخة","هەناردەکردنی کۆپی","导出副本")}
        </button>
      </fieldset>
      {error && <p className={s.error} role="alert">{error}</p>}
      {availability?.owner && <details className={s.recent} open={showHistory} onToggle={e=>setShowHistory(e.currentTarget.open)}>
        <summary>{t("Recent AI edits","آخر تعديلات الذكاء الاصطناعي","دوایین دەستکارییەکانی AI","最近 AI 编辑")} ({history.length})</summary>
        {history.map(row=><div key={row.id} className={s.bar}>
          <span>{tools[row.tool].name} · {new Date(row.startedAt).toLocaleString()}</span>
          {row.phase==="ready"?<button type="button" disabled={busy} onClick={()=>{setResult(row);setOriginal(false);setError("");}}>
            {t("View","عرض","بینین","查看")}</button>:pending(row)?t("Processing…","قيد التنفيذ…","جێبەجێ دەکرێت…","处理中…"):t("Failed","تعذّر","سەرکەوتوو نەبوو","失败")}
        </div>)}
      </details>}
    </div>
  </div>;
}
