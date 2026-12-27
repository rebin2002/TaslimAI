"use client";

import { useEffect, useId, useLayoutEffect, useRef, useState, type CSSProperties } from "react";
import { createPortal } from "react-dom";
import { Camera, Check, ChevronDown, Pause, PencilLine, Play, Sparkles, X } from "lucide-react";
import { cameraMoves, cameraSelection, paces, type CameraId, type Pace } from "@/lib/cameraMoves";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import s from "./MovieCameraMovement.module.css";

type Props = { value: string; onChange: (value: string) => void; disabled?: boolean };
function poster(id: CameraId): CSSProperties {
  return { backgroundImage: "url(/movie-camera/" + (id==="auto" || id==="custom" ? "static" : id) + ".webp)" };
}
const speed = { auto:1, slow:0.6, fast:1.6 };

function MotionClip({id, pace}:{id:CameraId; pace:Pace}) {
  const video = useRef<HTMLVideoElement>(null);
  useEffect(() => {
    if (video.current) video.current.playbackRate = speed[pace];
  },[pace]);
  return <video ref={video} src={"/movie-camera/"+id+".mp4"} autoPlay loop muted playsInline
    aria-hidden="true" disablePictureInPicture />;
}

export function CameraMovement({ value, onChange, disabled }:Props) {
  const {languagePackId:pack} = useLocale();
  const l = inLanguage(pack);
  const [open, setOpen] = useState(false);
  const selected = cameraSelection(value,pack);
  const title = l("Camera movement","حركة الكاميرا","جوڵەی کامێرا","镜头运动");
  return <>
    <button type="button" className={s.trigger} aria-haspopup="dialog" aria-expanded={open}
      disabled={disabled} onClick={()=>setOpen(true)}>
      <span className={s.thumb} style={poster(selected.id)} />
      <span className={s.selection}>
        <small>{title}</small>
        <strong>{selected.name}
          {selected.pace!=="auto" && " · "+(selected.pace==="slow" ? l("Slow","بطيئة","هێواش","慢速") : l("Fast","سريعة","خێرا","快速"))}
        </strong>
      </span>
      <ChevronDown size={18} aria-hidden />
    </button>
    {open && !disabled && createPortal(
      <CameraGallery value={value} onChange={onChange} title={title} dismiss={()=>setOpen(false)} />, document.body)}
  </>;
}

function CameraGallery({value,onChange,title,dismiss}:Props & {title:string;dismiss:()=>void}) {
  const {languagePackId:pack}=useLocale();
  const l=inLanguage(pack);
  const id=useId();
  const modal=useRef<HTMLDialogElement>(null);
  const moves=cameraMoves(pack);
  const saved=cameraSelection(value,pack);
  const [choice,setChoice]=useState<CameraId>(saved.id);
  const [pace,setPace]=useState<Pace>(saved.pace);
  const [custom,setCustom]=useState(saved.id==="custom" ? value : "");
  const [preview,setPreview]=useState<CameraId>();
  const [playing,setPlaying]=useState(()=>!window.matchMedia?.("(prefers-reduced-motion: reduce)").matches);
  const current=moves.find(m=>m.id===choice);
  const showPace=!!current && choice!=="static";
  const active=preview??choice;
  const direction=choice==="custom" ? custom.trim() : current ? current.text+(showPace?paces[pace]:"") : "";
  const speedLabel=l("Camera speed","سرعة الكاميرا","خێرایی کامێرا","运镜速度");
  const auto=l("Auto","تلقائي","خۆکار","自动");
  const customLabel=l("Custom","مخصّص","تایبەت","自定义");
  useLayoutEffect(()=>{
    const dialog=modal.current!;
    dialog.showModal();
    dialog.querySelector<HTMLElement>('button[data-movement][aria-pressed="true"]')?.scrollIntoView?.({block:"nearest"});
    const overflow=document.body.style.overflow;
    document.body.style.overflow="hidden";
    return ()=>{dialog.close();document.body.style.overflow=overflow;};
  },[]);
  return <dialog className={s.modal} ref={modal} aria-labelledby={id}
    onCancel={e=>{e.preventDefault();dismiss();}}
    onClick={e=>{if(e.target===e.currentTarget)dismiss();}}>
    <div className={s.body}>
      <header className={s.header}>
        <h2 id={id}><Camera size={21} aria-hidden />{title}</h2>
        <button type="button" className={s.icon} onClick={()=>setPlaying(p=>!p)}
          aria-label={playing ? l("Pause previews","إيقاف المعاينات","ڕاگرتنی پێشبینین","暂停预览") : l("Play previews","تشغيل المعاينات","پیشاندانی پێشبینین","播放预览")}>
          {playing ? <Pause size={17}/> : <Play size={17}/>}
        </button>
        <button type="button" className={s.icon} aria-label={l("Close","إغلاق","داخستن","关闭")} onClick={dismiss}><X size={20}/></button>
      </header>
      <div className={s.tools}>
        <button type="button" aria-pressed={choice==="auto"} onClick={()=>setChoice("auto")}><Sparkles size={15}/>{auto}</button>
        <button type="button" aria-pressed={choice==="custom"} onClick={()=>setChoice("custom")}><PencilLine size={15}/>{customLabel}</button>
        <small>{l("Select a move to preview it. The final shot may look different.","اختر حركة لمعاينتها. قد تختلف اللقطة النهائية.","جوڵەیەک هەڵبژێرە بۆ پێشبینین. لەوانەیە گرتەی کۆتایی جیاواز بێت.","选择运镜查看预览。最终效果可能有所不同。")}</small>
      </div>
      {choice==="custom" && <textarea className={s.custom} dir="auto" aria-label={l("Custom movement","حركة مخصّصة","جوڵەی تایبەت","自定义运镜")}
        placeholder={l("Describe how the camera should move","صِف حركة الكاميرا","جوڵەی کامێرا وەسف بکە","描述镜头如何移动")}
        value={custom} onChange={e=>setCustom(e.target.value)} rows={2}/>}
      <div className={s.grid} onPointerLeave={()=>setPreview(undefined)}>
        {moves.map(m=><button type="button" key={m.id} data-movement={m.id} className={s.tile} aria-pressed={choice===m.id}
          onPointerEnter={e=>{if(e.pointerType==="mouse")setPreview(m.id);}}
          onFocus={()=>setPreview(m.id)} onBlur={()=>setPreview(undefined)}
          onClick={()=>{setChoice(m.id);setPreview(m.id);}}>
          <span className={s.frame} style={poster(m.id)}>
            {playing && active===m.id && m.id!=="static" && <MotionClip id={m.id} pace={pace} />}
            {choice===m.id && <span className={s.tick}><Check size={15} strokeWidth={3}/></span>}
          </span>
          {m.name}
        </button>)}
      </div>
      <footer className={s.footer}>
        <strong aria-live="polite">{current?.name??(choice==="auto"?auto:customLabel)}</strong>
        {showPace && <label>{speedLabel}
          <select aria-label={speedLabel} value={pace} onChange={e=>setPace(e.target.value as Pace)}>
            <option value="auto">{auto}</option>
            <option value="slow">{l("Slow","بطيئة","هێواش","慢速")}</option>
            <option value="fast">{l("Fast","سريعة","خێرا","快速")}</option>
          </select>
        </label>}
        <button type="button" className={s.apply} disabled={choice==="custom"&&!direction}
          onClick={()=>{onChange(direction);dismiss();}}>
          <Check size={17}/>{l("Apply","تطبيق","جێبەجێکردن","应用")}
        </button>
      </footer>
    </div>
  </dialog>;
}
