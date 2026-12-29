"use client";
import { SupportLink } from "../SupportLink";
import Link from "next/link";
import { useEffect, useRef, useState } from "react";
import { useLocale } from "@/components/LocaleProvider";
import {
  isSupportedProductAdImage,
  type CampaignInput,
} from "@/components/ProductAdInputWizard";
import { useMovieOptions } from "@/components/MovieOutput";
import { names, usd } from "@/lib/movieOutput";
import { readDraft, saveDraft, switchCopy, type Draft, type Presenter } from "./campaignDraft";
import { Gallery } from "./Gallery";
import { campaignRatio, choices, type AdTemplate } from "./campaign";
import {
  retailLanguage,
  inLanguage,
  languages,
  type CopyLanguage,
} from "./copy";
import { paint, palettes, saveFile, type Poster } from "./poster";
import s from "./Retail.module.css";

type Tab = "templates" | "poster" | "cast" | "quick";
type Work = Draft & { photo: File | null; logo: File | null; option: string };

function loadImage(file: File) {
  const url = URL.createObjectURL(file);
  const img = new Image();
  img.src = url;
  return img
    .decode()
    .then(() => {
      if (!img.naturalWidth || img.naturalWidth * img.naturalHeight > 40000000)
        throw new Error("Image too large");
      return img;
    })
    .finally(() => URL.revokeObjectURL(url));
}
function drawDownload(canvas: HTMLCanvasElement) {
  return new Promise<Blob>((resolve, reject) =>
    canvas.toBlob(
      (data) =>
        data ? resolve(data) : reject(new Error("Export unavailable")),
      "image/png",
    ),
  );
}

export function CampaignStudio({
  initial,
  tab,
  choose,
}: {
  initial?: CampaignInput;
  tab: Tab;
  choose: (tab: Tab) => void;
}) {
  const { languagePackId } = useLocale();
  const t = inLanguage(languagePackId);
  const menu = useMovieOptions();
  const [work, setWork] = useState<Work>(() => ({
    poster: {
      product: initial?.name ?? "",
      headline: initial?.benefit ?? "",
      language: retailLanguage(languagePackId),
      ratio: campaignRatio(initial?.format),
      offer: "",
      dealer: "",
      cta: "",
      color: palettes[0][0],
    },
    photo: initial?.photo ?? null,
    logo: initial?.logo ?? null,
    seconds: 10,
    option: "",
    cast: { name: "", dialect: "", voice: "", script: "", look: "" },
    by: "",
  }));
  const { poster: p, photo, logo, cast, template, seconds, option } = work;
  const [error, fail] = useState("");
  const [rights, confirmRights] = useState(false);
  const [reviewed, review] = useState<Work | null>(null);
  const [completed, complete] = useState<Work | null>(null);
  const canvas = useRef<HTMLCanvasElement>(null);
  const [imageError, setImageError] = useState<{
    poster: Poster;
    message: "size" | "image";
  } | null>(null);
  const [ready, painted] = useState<Poster | null>(null);
  const canSee = photo && ready === p;
  const withCast = Object.values(cast).some((v) => v.trim());
  const validCast =
    !withCast ||
    [cast.name, cast.voice, cast.dialect, cast.script].every((x) => x.trim());
  const available = choices(menu, seconds, p.ratio);
  const selected = available.find(
    (row) => row.quality + "/" + row.resolution === option,
  );
  const amount = selected?.amounts[seconds];
  const approved = reviewed === work && rights && canSee;
  const badImage = t(
    "Choose a valid JPG, PNG or WebP up to 10 MB and 40 megapixels.",
    "اختر صورة JPG أو PNG أو WebP حتى 10 ميغابايت و40 ميغابكسل.",
    "وێنەی JPG یان PNG یان WebP تا ١٠ مێگابایت و ٤٠ مێگاپیکسڵ هەڵبژێرە.",
    "请选择不超过 10 MB 且不超过 4000 万像素的 JPG、PNG 或 WebP。",
  );
  const saveError = t(
    "Could not export. Check the image and try again.",
    "تعذّر التصدير. تحقق من الصورة وحاول مجدداً.",
    "داگرتن سەرکەوتوو نەبوو. وێنەکە بپشکنە.",
    "无法导出，请检查图片后重试。",
  );
  function update(change: Partial<Work>) {
    setWork({ ...work, ...change });
    fail("");
    confirmRights(false);
    review(null);
  }
  function edit(change: Partial<Poster>) {
    update({ poster: { ...p, ...change } });
  }
  function pick(item: AdTemplate) {
    update({
      template: item,
      seconds: item.seconds || work.seconds,
      translations: undefined,
      option: "",
      poster: {
        ...p,
        ratio: item.ratio,
        headline: item.hook[p.language],
        cta: item.cta[p.language],
      },
    });
    choose("poster");
  }
  const [fileKey, resetFiles] = useState(0);
  async function openDraft(file: File) {
    try {
      if (file.size > 100000) throw new Error();
      const draft = readDraft(await file.text());
      if (!window.confirm(t("Replace this draft and reattach your images?", "استبدال المسودة وإرفاق الصور مجدداً؟", "ڕەشنووسەکە بگۆڕیت و وێنەکان دووبارە دابنێیت؟", "替换当前草稿并重新添加图片？"))) return;
      update({...draft, photo:null, logo:null, option:""});
      complete(null);
      setImageError(null);
      resetFiles((value) => value + 1);
    } catch {
      fail(t("Choose a valid Taslim ad draft.", "اختر مسودة إعلان سليمة من تسليم.", "ڕەشنووسێکی دروستی تەسلیم هەڵبژێرە.", "请选择有效的 Taslim 广告草稿。"));
    }
  }
  function attach(key: "photo" | "logo", file?: File) {
    if (!file) return;
    const ok = isSupportedProductAdImage(file);
    update({ [key]: ok ? file : null, poster: { ...p } });
    if (!ok) fail(badImage);
  }
  // The poster object is replaced on every image or overlay change. A late
  // image decode can never approve a different revision or restore an old file.
  useEffect(() => {
    const target = canvas.current;
    if (!target || !photo) return;
    let active = true;
    Promise.all([loadImage(photo), logo ? loadImage(logo) : undefined])
      .then(([photoImage, logoImage]) => {
        if (!active) return;
        paint(target, p, photoImage, logoImage);
        painted(p);
        setImageError(null);
      })
      .catch((err) => {
        if (active)
          setImageError({
            poster: p,
            message: err instanceof RangeError ? "size" : "image",
          });
      });
    return () => {
      active = false;
    };
  }, [p, photo, logo]);
  async function exportPoster() {
    const target = canvas.current;
    if (!approved || !target) return;
    try {
      const data = await drawDownload(target);
      if (canvas.current === target && target.isConnected) {
        saveFile(data, "Taslim-poster-" + p.language + ".png");
        complete(work);
      }
    } catch {
      fail(saveError);
    }
  }
  function brief() {
    if (!approved) return;
    const data = {
      type: "Taslim campaign brief",
      product: p.product,
      copy: p,
      creator: work.by,
      template: template?.id,
      scene: template?.scene,
      continuousClipSeconds: p.ratio === "1:1" ? null : seconds,
      requestedOutput: selected
        ? {
            quality: selected.quality,
            resolution: selected.resolution,
            estimateUsd: amount,
          }
        : null,
      presenter: withCast ? cast : null,
      notes:
        "Planning only. Reattach original assets in Movie Studio and verify model, rights, voice and current quote before rendering.",
    };
    saveFile(
      new Blob([JSON.stringify(data, null, 2)], { type: "application/json" }),
      "Taslim-campaign.json",
    );
  }
  const lang = (
    <label>
      {t("Ad language", "لغة الإعلان", "زمانی ڕیکلام", "广告语言")}
      <select
        value={p.language}
        onChange={(e) => update(switchCopy(work, e.target.value as CopyLanguage))}
      >
        {Object.entries(languages).map(([id, label]) => (
          <option key={id} value={id}>
            {label}
          </option>
        ))}
      </select>
    </label>
  );
  const back = (
    <button className={s.action} type="button" onClick={() => choose("poster")}>
      {t(
        "Back to campaign",
        "العودة إلى الحملة",
        "گەڕانەوە بۆ کەمپین",
        "返回广告",
      )}
    </button>
  );
  const posterFields = {
    product: t("Product name", "اسم المنتج", "ناوی بەرهەم", "产品名称"),
    headline: t("Headline", "العنوان", "سەردێڕ", "标题"),
    offer: t("Price or offer", "السعر أو العرض", "نرخ یان ئۆفەر", "价格或优惠"),
    dealer: t(
      "Store or dealer",
      "المتجر أو الموزع",
      "فرۆشگا یان فرۆشیار",
      "门店或经销商",
    ),
    cta: t("Call to action", "عبارة الدعوة", "بانگەواز", "行动号召"),
  };
  const castFields = {
    name: t("Character name", "اسم الشخصية", "ناوی کەسایەتی", "角色名称"),
    dialect: t("Dialect", "اللهجة", "زار", "方言"),
    voice: t("Voice to match", "الصوت المطلوب", "دەنگی پێویست", "对应音色"),
    look: t("Appearance notes", "وصف المظهر", "وەسفی ڕووخسار", "外观描述"),
    script: t("Spoken lines", "الحوار", "دیالۆگ", "台词"),
  };
  return (
    <>
      <section className={s.panel} hidden={tab !== "templates"}>
        <div className={s.line}>
          {lang}
          {back}
        </div>
        <Gallery
          language={p.language}
          pack={languagePackId}
          current={template?.id}
          pick={pick}
        />
      </section>
      <section className={s.panel} hidden={tab !== "cast"}>
        <h1>
          {t(
            "Presenter brief",
            "ملف المقدّم",
            "پڕۆفایلی پێشکەشکار",
            "出镜人设定",
          )}
        </h1>
        <p className={s.hint}>
          {t(
            "Keep a consistent character across dealer offers. These notes travel with the brief. Preview and approve the actual voice in Movie Studio.",
            "استخدم نفس الشخصية لكل الموزعين. تُحفظ الملاحظات في الملف. عاين الصوت واعتمده في استوديو الأفلام.",
            "هەمان کەسایەتی بۆ هەموو فرۆشیارەکان بەکاربهێنە. لە ستۆدیۆی فیلم دەنگ تاقی بکەرەوە و پەسەندی بکە.",
            "不同门店共用同一角色设定。说明随简报导出，实际音色需在电影工作室试听确认。",
          )}
        </p>
        <div className={s.group}>
          {lang}
          {(Object.keys(castFields) as Array<keyof Presenter>).map((field) => (
            <label key={field} className={field === "script" ? s.full : ""}>
              {castFields[field]}
              {field === "script" ? (
                <textarea
                  dir="auto"
                  value={cast.script}
                  maxLength={1000}
                  onChange={(e) =>
                    update({ cast: { ...cast, script: e.target.value } })
                  }
                />
              ) : (
                <input
                  dir="auto"
                  placeholder={
                    field === "dialect" && p.language === "ku"
                      ? "سۆرانی"
                      : undefined
                  }
                  value={cast[field]}
                  maxLength={150}
                  onChange={(e) =>
                    update({ cast: { ...cast, [field]: e.target.value } })
                  }
                />
              )}
            </label>
          ))}
        </div>
        <div className={s.actions}>
          {back}
          <button
            type="button"
            className={s.action}
            onClick={() =>
              update({
                cast: {
                  name: "",
                  voice: "",
                  dialect: "",
                  look: "",
                  script: "",
                },
              })
            }
          >
            {t(
              "Remove presenter",
              "إزالة المقدّم",
              "لابردنی پێشکەشکار",
              "移除角色",
            )}
          </button>
        </div>
      </section>
      <div hidden={tab !== "poster"}>
        <div className={s.columns}>
          <section className={s.panel}>
            <div className={s.line}>
              <h1>
                {t(
                  "Product campaign",
                  "حملة المنتج",
                  "کەمپینی بەرهەم",
                  "产品广告",
                )}
              </h1>
              <button
                type="button"
                className={s.action}
                onClick={() => choose("templates")}
              >
                {template?.id ??
                  t(
                    "Browse templates",
                    "تصفّح القوالب",
                    "قاڵبەکان ببینە",
                    "浏览模板",
                  )}
              </button>
            </div>
            <div className={s.line}>
              <button className={s.action} type="button" onClick={() =>
                saveFile(new Blob([saveDraft(work)], {type:"application/json"}), "Taslim-ad-draft.json")
              }>{t("Save draft", "حفظ المسودة", "پاشەکەوتکردنی ڕەشنووس", "保存草稿")}</button>
              <label>{t("Open draft", "فتح مسودة", "کردنەوەی ڕەشنووس", "打开草稿")}
                <input type="file" accept=".json,application/json" onChange={(event) => {
                  const file = event.currentTarget.files?.[0];
                  event.currentTarget.value = "";
                  if (file) void openDraft(file);
                }} />
              </label>
            </div>
            <p className={s.hint}>{t(
              "Drafts save text and settings on your device. Reattach your images and approve the preview again when you reopen one.",
              "تُحفَظ النصوص والإعدادات على جهازك. أعد إرفاق الصور واعتماد المعاينة عند فتح المسودة.",
              "دەق و ڕێکخستنەکان لەسەر ئامێرەکەت پاشەکەوت دەبن. لە کاتی کردنەوەدا وێنەکان دووبارە دابنێ و پێشبینینەکە پەسەند بکە.",
              "草稿将文字和设置保存到本机。重新打开时，请再次添加图片并确认预览。"
            )}</p>
            <p className={s.hint}>
              {t(
                "Files stay in this tab. Download before leaving. Nothing is uploaded or charged.",
                "الملفات في هذا التبويب فقط. نزّلها قبل المغادرة. لا رفع ولا رسوم.",
                "فایلەکان لەم تابەدا دەمێنن. پێش دەرچوون دایانبگرە. هیچ بارکردن یان تێچوویەک نییە.",
                "文件仅保留在当前标签页。请在离开前下载。不会上传或扣款。",
              )}
            </p>
            <div className={s.group}>
              {(["photo", "logo"] as const).map((key) => (
                <label key={key}>
                  {key === "photo"
                    ? t(
                        "Product photo",
                        "صورة المنتج",
                        "وێنەی بەرهەم",
                        "产品照片",
                      )
                    : t(
                        "Logo (optional)",
                        "الشعار (اختياري)",
                        "لۆگۆ (ئارەزوومەندانە)",
                        "标志（可选）",
                      )}
                  <input
                    key={fileKey}
                    type="file"
                    accept="image/png,image/jpeg,image/webp"
                    onChange={(e) => {
                      attach(key, e.target.files?.[0]);
                      e.target.value = "";
                    }}
                  />
                  <span className={s.hint} dir="auto">
                    {work[key]?.name}
                  </span>
                </label>
              ))}
              {logo && (
                <button
                  className={s.action}
                  type="button"
                  onClick={() => update({ logo: null, poster: { ...p } })}
                >
                  {t("Remove logo", "حذف الشعار", "لابردنی لۆگۆ", "删除标志")}
                </button>
              )}
              {lang}
              {(
                Object.keys(posterFields) as Array<keyof typeof posterFields>
              ).map((key) => (
                <label key={key} className={key === "headline" ? s.full : ""}>
                  {posterFields[key]}
                  <input
                    dir="auto"
                    value={p[key]}
                    maxLength={key === "headline" ? 120 : 64}
                    onChange={(e) => edit({ [key]: e.target.value })}
                  />
                </label>
              ))}
              <label>
                {t(
                  "Creator credit in brief",
                  "اسم المصمم في الملف",
                  "ناوی دیزاینەر لە فایل",
                  "简报署名",
                )}
                <input
                  value={work.by}
                  dir="auto"
                  maxLength={80}
                  onChange={(e) => update({ by: e.target.value })}
                />
              </label>
              <label>
                {t("Format", "المقاس", "پێوەر", "比例")}
                <select
                  dir="ltr"
                  value={p.ratio}
                  onChange={(e) =>
                    update({
                      poster: { ...p, ratio: e.target.value },
                      option: "",
                    })
                  }
                >
                  <option>1:1</option>
                  <option>9:16</option>
                  <option>16:9</option>
                </select>
              </label>
              <label>
                {t("Palette", "الألوان", "ڕەنگەکان", "配色")}
                <select
                  value={p.color}
                  onChange={(e) => edit({ color: e.target.value })}
                >
                  {palettes.map(([value], i) => (
                    <option key={value} value={value}>
                      {
                        [
                          t("Jade", "يشم", "سەوز", "翡翠"),
                          t("Plum", "برقوقي", "مۆر", "梅紫"),
                          t("Midnight", "كحلي", "شینی تۆخ", "深蓝"),
                        ][i]
                      }
                    </option>
                  ))}
                </select>
              </label>
            </div>
            <details>
              <summary>
                {t(
                  "Plan one continuous video",
                  "خطّط لفيديو واحد متصل",
                  "پلان بۆ یەک ڤیدیۆی بەردەوام",
                  "规划连续视频",
                )}
              </summary>
              <div className={s.group}>
                <label>
                  {t("Seconds", "ثوانٍ", "چرکە", "秒")}
                  <select
                    value={seconds}
                    onChange={(e) =>
                      update({ seconds: Number(e.target.value), option: "" })
                    }
                  >
                    {[5, 10, 15, 20, 30].map((n) => (
                      <option
                        key={n}
                        disabled={!choices(menu, n, p.ratio).length}
                      >
                        {n}
                      </option>
                    ))}
                  </select>
                </label>
                <label>
                  {t(
                    "Quality and resolution",
                    "الجودة والدقة",
                    "کوالیتی و ڕوونی",
                    "质量与分辨率",
                  )}
                  <select
                    value={option}
                    onChange={(e) => update({ option: e.target.value })}
                  >
                    <option value="">
                      {t(
                        "No video selected",
                        "بدون فيديو",
                        "بێ ڤیدیۆ",
                        "未选视频",
                      )}
                    </option>
                    {available.map((row) => {
                      const id = row.quality + "/" + row.resolution;
                      return (
                        <option key={id} value={id}>
                          {names[row.quality as keyof typeof names] ??
                            row.quality}{" "}
                          · {row.resolution}
                        </option>
                      );
                    })}
                  </select>
                </label>
              </div>
              <p className={s.hint}>
                {amount
                  ? t(
                      "Video estimate",
                      "تقدير الفيديو",
                      "خەمڵاندنی ڤیدیۆ",
                      "视频预估",
                    ) +
                    " · " +
                    usd(amount)
                  : p.ratio === "1:1"
                    ? t(
                        "Square is for posters. Choose 9:16 or 16:9 for video planning.",
                        "المقاس المربع للملصقات. اختر 9:16 أو 16:9 لتخطيط الفيديو.",
                        "چوارگۆشە بۆ پۆستەرە. بۆ پلانی ڤیدیۆ 9:16 یان 16:9 هەڵبژێرە.",
                        "正方形适用于海报。请切换到 9:16 或 16:9 来规划视频。",
                      )
                    : !available.length
                      ? t(
                          "No live quote. You can still export the poster.",
                          "لا يوجد تقدير متاح. ما زال تصدير الملصق ممكناً.",
                          "نرخ بەردەست نییە. دەتوانیت پۆستەر دابگریت.",
                          "当前没有报价，仍可导出海报。",
                        )
                      : null}
              </p>
              {template && (
                <p dir="ltr" lang="en">
                  {template.scene}
                </p>
              )}
              <Link href="/create/movie" target="_blank" rel="noopener">
                {t(
                  "Confirm the final quote in Movie Studio",
                  "أكّد السعر النهائي في استوديو الأفلام",
                  "نرخی کۆتایی لە ستۆدیۆی فیلم پشتڕاست بکەرەوە",
                  "在电影工作室确认最终报价",
                )}
              </Link>
            </details>
          </section>
          <section className={s.side}>
            <h2>
              {t(
                "Poster preview",
                "معاينة الملصق",
                "پێشبینینی پۆستەر",
                "海报预览",
              )}
            </h2>
            <canvas
              ref={canvas}
              className={s.canvas}
              style={{ display: canSee ? "block" : "none" }}
              role="img"
              aria-label={
                [p.product, p.headline, p.offer, p.cta, p.dealer]
                  .filter(Boolean)
                  .join(" · ") || posterFields.product
              }
            />
            {!photo && (
              <p className={s.hint}>
                {t(
                  "Add your product photo to begin.",
                  "أضف صورة منتجك للبدء.",
                  "وێنەی بەرهەم زیاد بکە.",
                  "先添加产品照片。",
                )}
              </p>
            )}
            {imageError?.poster === p && (
              <p className={s.error} role="alert">
                {imageError.message === "image"
                  ? badImage
                  : t(
                      "Shorten the text to fit the poster.",
                      "اختصر النص ليناسب الملصق.",
                      "دەق کورت بکەرەوە.",
                      "请缩短文字。",
                    )}
              </p>
            )}
            {error && (
              <p className={s.error} role="alert">
                {error} <SupportLink topic="Product Ad" />
              </p>
            )}
            {!validCast && (
              <p role="alert">
                {t(
                  "Complete or remove the presenter details.",
                  "أكمل بيانات المقدّم أو أزله.",
                  "زانیارییەکانی پێشکەشکار تەواو بکە یان بیسڕەوە.",
                  "请补全或移除角色信息。",
                )}
              </p>
            )}
            <label>
              <input
                type="checkbox"
                checked={rights}
                disabled={!canSee || !p.product.trim() || !validCast}
                onChange={(e) => {
                  confirmRights(e.target.checked);
                  review(e.target.checked ? work : null);
                }}
              />
              {t(
                "I approve this draft and confirm the assets, claims and permissions.",
                "أوافق على المسودة وأؤكد صحة المعلومات وحقوق الاستخدام.",
                "ڕەشنووسەکە پەسەند دەکەم و مافەکان و زانیارییەکان پشتڕاست دەکەمەوە.",
                "我已确认草稿、素材授权和宣传信息。",
              )}
            </label>
            <p className={s.hint}>
              {t(
                "Poster export is free. No video is generated.",
                "تصدير الملصق مجاني. لا يتم إنشاء فيديو.",
                "داگرتنی پۆستەر بەخۆڕاییە. ڤیدیۆ دروست ناکرێت.",
                "免费导出海报，不会生成视频。",
              )}
            </p>
            <div className={s.actions}>
              <button
                className={s.primary}
                type="button"
                disabled={!approved}
                onClick={exportPoster}
              >
                {t("Download PNG", "تنزيل PNG", "داگرتنی PNG", "下载 PNG")}
              </button>
              <button
                className={s.action}
                type="button"
                disabled={!approved}
                onClick={brief}
              >
                {t("Save brief", "حفظ الملف", "پاشەکەوتکردن", "保存简报")}
              </button>
            </div>
            {completed === work && (
              <p role="status">
                {t(
                  "Download requested. Change the dealer and price to create another version.",
                  "طُلب التنزيل. غيّر الموزع والسعر لإنشاء نسخة أخرى.",
                  "داگرتن داواکرا. بۆ وەشانێکی تر نرخ و فرۆشیار بگۆڕە.",
                  "已请求下载。更改门店和价格可生成其他版本。",
                )}
              </p>
            )}
          </section>
        </div>
      </div>
    </>
  );
}
