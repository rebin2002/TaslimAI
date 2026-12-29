"use client";

import { useEffect, useState, type FormEvent } from "react";
import { api, type FullMovieSettings, type Project } from "@/lib/api";
import { MovieSoundLayers, fullSound } from "./MovieSoundLayers";
import { defaults } from "@/lib/movieOutput";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import { DirectorCheck, MovieSettings, useMovieOptions } from "./MovieOutput";
import styles from "./MovieEntry.module.css";

const looks = ["cinematic", "documentary", "animation", "commercial", "experimental"];
const guideFields = [
  ["visualLanguage", "visualLanguage"], ["cameraLanguage", "cameraLanguage"],
  ["colorAndLighting", "colorLighting"], ["soundAndNarration", "soundNarration"],
] as const;

export function FullMovieSettingsPanel({ id, workspaceId, onRefresh, close }: {
  id: string; workspaceId: string; onRefresh: () => Promise<void>; close: () => void;
}) {
  const { t, languagePackId } = useLocale();
  const copy = inLanguage(languagePackId);
  const [draft, setDraft] = useState<FullMovieSettings>();
  const [projects, setProjects] = useState<Project[]>([]);
  const [error, setError] = useState("");
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const menu = useMovieOptions();

  useEffect(() => {
    let live = true;
    void api.fullMovieSettings(id).then(async settings => {
      if (!live) return;
      setDraft(settings);
      if (settings.canLink || settings.projectId) {
        const items = await api.listProjects(workspaceId, "Active");
        if (live) setProjects(items);
      }
    }).catch(cause => { if (live) setError(cause instanceof Error ? cause.message : t("movie.error")); });
    return () => { live = false; };
  }, [id, workspaceId, t]);

  function change(fields: Partial<FullMovieSettings>) {
    setSaved(false);
    setDraft(current => current && { ...current, ...fields });
  }

  async function save(event: FormEvent) {
    event.preventDefault();
    if (!draft?.canEdit || saving) return;
    setSaving(true);
    setError("");
    setSaved(false);
    try {
      const result = await api.saveFullMovieSettings(id, draft);
      setDraft(result);
      setSaved(true);
      await onRefresh();
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : t("movie.error"));
    } finally {
      setSaving(false);
    }
  }

  const output = draft?.outputSettings ?? { ...defaults, audio: false };
  return <form className={styles.settings} onSubmit={save} aria-label={copy("Project settings","إعدادات المشروع","ڕێکخستنەکانی پڕۆژە","项目设置")}>
    {!draft && !error && <p role="status">…</p>}
    {draft && <fieldset disabled={saving || !draft.canEdit} className={styles.fields}>
      <label className="movie-field"><span>{t("movie.descriptionLabel")}</span>
        <textarea dir="auto" value={draft.description} rows={4} maxLength={8000} placeholder={t("movie.descriptionPlaceholder")}
          onChange={e=>change({description:e.target.value})}/>
      </label>
      <div className={styles.grid}>
        <label className="movie-field"><span>{t("movie.duration")}</span>
          <div className="movie-input-with-suffix">
            <input type="number" min={1} max={7200} required disabled={!draft.canEditRuntime} value={draft.durationSeconds || ""}
              onChange={e=>change({durationSeconds:Number(e.target.value)})}/>
            <em>{t("movie.seconds")}</em>
          </div>
          {!draft.canEditRuntime && <small>{copy("Runtime locked","مدة العرض مقفلة","ماوەکە داخراوە","时长已锁定")}</small>}
        </label>
        <label className="movie-field"><span>{t("movie.aspect")}</span>
          <select value={draft.aspectRatio} onChange={e=>change({aspectRatio:e.target.value})}>
            {["16:9","9:16","1:1","4:5","4:3"].map(r=><option key={r}>{r}</option>)}
          </select>
        </label>
        <label className="movie-field"><span>{t("movie.style")}</span>
          <select value={draft.style} onChange={e=>change({style:e.target.value})}>
            {!looks.includes(draft.style) && <option value={draft.style}>{draft.style}</option>}
            {looks.map(look=><option key={look} value={look}>{t(`movie.style.${look}`)}</option>)}
          </select>
        </label>
        <label className="movie-field"><span>{t("movie.language")}</span>
          <select value={draft.language} onChange={e=>change({language:e.target.value})}>
            <option value="en">English</option><option value="ar">العربية</option><option value="ku">کوردی</option>
            {!["en","ar","ku"].includes(draft.language) && <option value={draft.language}>{draft.language}</option>}
          </select>
        </label>
      </div>
      <label className="movie-field"><span>{t("movie.project")}</span>
        <select disabled={!draft.canLink} value={draft.projectId ?? ""} onChange={e=>change({projectId:e.target.value || null})}>
          <option value="">{t("movie.noProject")}</option>
          {draft.projectId && !projects.some(p=>p.id===draft.projectId) && <option value={draft.projectId}>{copy("Linked project","مشروع مرتبط","پڕۆژەی بەستراو","已关联的项目")}</option>}
          {projects.map(p=><option key={p.id} value={p.id}>{p.name}</option>)}
        </select>
        <small>{draft.canLink ? copy("Link once, before adding cast, locations or scenes.",
          "اربطه مرة واحدة قبل إضافة الشخصيات أو المواقع أو المشاهد.",
          "پێش زیادکردنی کارەکتەر، شوێن یان دیمەن جارێک بیبەستەوە.","在添加角色、地点或场景前可关联一次。") :
          copy("Project link locked","رابط المشروع مقفل","بەستەری پڕۆژە داخراوە","项目关联已锁定")}</small>
      </label>
      <label className="movie-field"><span>{t("movie.instructions")}</span>
        <textarea rows={3} maxLength={8000} dir="auto" value={draft.additionalInstructions ?? ""} placeholder={t("movie.instructionsPlaceholder")}
          onChange={e=>change({additionalInstructions:e.target.value})}/>
      </label>
      <details className={styles.guide}>
        <summary>{t("movie.guideTitle")}</summary>
        <fieldset className={styles.fields} disabled={draft.guideLocked}>
          <p className="movie-field-note">{draft.guideLocked ? copy("Continuity guide locked","دليل الاستمرارية مقفل","ڕێبەری بەردەوامی داخراوە","连贯性指南已锁定") : t("movie.guideIntro")}</p>
          <div className={styles.grid}>{guideFields.map(([key,label])=>
            <label className="movie-field" key={key}><span>{t("movie."+label)}</span>
              <input dir="auto" maxLength={4000} value={draft[key]} placeholder={t("movie."+label+"Placeholder")}
                onChange={e=>change({[key]:e.target.value})}/>
            </label>)}</div>
          <label className="movie-field"><span>{t("movie.continuityRules")}</span>
            <textarea dir="auto" rows={3} maxLength={8000} value={draft.continuityRules} placeholder={t("movie.continuityRulesPlaceholder")}
              onChange={e=>change({continuityRules:e.target.value})}/>
          </label>
        </fieldset>
      </details>
      <MovieSettings menu={menu} value={fullSound(output)} ratio={draft.aspectRatio}
        onChange={next=>change({outputSettings:{...output,resolution:next.resolution,quality:next.quality}})}/>
      <fieldset className={styles.panel}>
        <legend>{copy("Sound layers","طبقات الصوت","چینەکانی دەنگ","声音图层")}</legend>
        <MovieSoundLayers value={fullSound(output)}
          onChange={next=>change({outputSettings:{...next,independentSound:true,audio:false}})}/>
        <small>{copy("Applies to new shot renders and exports. Set up and approve each speaker in Production → Dialogue & voice. Review lip timing after rendering.",
          "تُطبّق على اللقطات الجديدة والتصدير. اعتمد كل متحدث في الإنتاج ← الحوار والصوت وراجع حركة الشفاه.",
          "بۆ گرتە نوێکان و هەناردەکردن. دەنگی قسەکەران لە بەرهەمهێنان ← دیالۆگ و دەنگ پەسەند بکە و جوڵەی لێو بپشکنە.",
          "用于新镜头和导出。在制作 → 对白与配音中确认每位说话者，生成后检查口型。")}</small>
      </fieldset>
      {draft.outputSettings ? <button className="movie-workspace-button is-secondary" type="button" onClick={()=>change({outputSettings:null})}>
        {copy("Clear output defaults","مسح إعدادات الإخراج الافتراضية","سڕینەوەی ڕێکخستنی بنەڕەتی","清除输出默认值")}</button> :
        <button className="movie-workspace-button is-secondary" type="button" onClick={()=>change({outputSettings:output})}>
          {copy("Use these defaults for new shots","استخدم هذه الإعدادات للقطات الجديدة","ئەم ڕێکخستنانە بۆ گرتە نوێکان بەکاربهێنە","对新镜头使用这些默认值")}</button>}
      <DirectorCheck input={{scope:"Full",workspaceId,seconds:draft.durationSeconds,prompt:draft.description,
        context:[draft.cameraLanguage,draft.additionalInstructions].filter(Boolean).join("\n"),language:draft.language}}
        menu={menu} output={output} ratio={draft.aspectRatio} disabled={!draft.description.trim() || !draft.durationSeconds}
        apply={draft.canEditRuntime ? (durationSeconds,description)=>change({durationSeconds,description}) : undefined}/>
    </fieldset>}
    {error && <div className="form-error" role="alert">{error}</div>}
    {saved && <p role="status">{copy("Project settings saved.","تم حفظ إعدادات المشروع.","ڕێکخستنەکانی پڕۆژە پاشەکەوت کران.","已保存项目设置。")}</p>}
    <div className={styles.steps}>
      {draft?.canEdit && <button className="movie-workspace-button is-primary" disabled={saving} type="submit">
        {saving ? t("movie.saving") : copy("Save project settings","حفظ إعدادات المشروع","پاشەکەوتکردنی ڕێکخستنەکانی پڕۆژە","保存项目设置")}</button>}
      <button className="movie-workspace-button is-secondary" type="button" disabled={saving} onClick={close}>
        {copy("Close","إغلاق","داخستن","关闭")}</button>
    </div>
  </form>;
}
