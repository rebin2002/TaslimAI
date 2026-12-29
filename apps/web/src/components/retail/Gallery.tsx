import { useState } from "react";
import { inLanguage, type CopyLanguage } from "./copy";
import { templates, findAds, type AdTemplate } from "./campaign";
import s from "./Retail.module.css";
export function Gallery({
  language,
  pack,
  pick,
  current,
}: {
  language: CopyLanguage;
  pack: string;
  pick: (ad: AdTemplate) => void;
  current?: string;
}) {
  const t = inLanguage(pack);
  const [term, search] = useState("");
  const [group, category] = useState("");
  const [ratio, format] = useState("");
  const [duration, length] = useState("");
  const [count, show] = useState(12);
  const [iraqOnly, setIraqOnly] = useState(false);
  const rows = findAds(language, term, group, ratio, duration)
    .filter((item) => !iraqOnly || item.id.startsWith("IQ-"));
  const still = t("Still image", "صورة ثابتة", "وێنەی جێگیر", "静态图");
  const categories = {
    GP: t("Products", "منتجات", "بەرهەم", "产品"),
    CAR: t("Cars & dealers", "سيارات ومعارض", "ئۆتۆمبێل", "汽车与经销商"),
    RE: t("Real estate", "عقارات", "خانووبەرە", "房地产"),
    REST: t("Restaurants", "مطاعم", "چێشتخانە", "餐饮"),
    FASH: t(
      "Fashion & cosmetics",
      "أزياء وتجميل",
      "مۆدە و جوانکاری",
      "时尚美妆",
    ),
    CINE: t("Cinematic", "سينمائي", "سینەمایی", "电影风格"),
    SOC: t("Social", "تواصل اجتماعي", "تۆڕە کۆمەڵایەتییەکان", "社交媒体"),
    BIZ: t("Business", "أعمال", "بازرگانی", "商务"),
  };
  const all = t("All", "الكل", "هەموو", "全部");
  return (
    <>
      <h1>
        {t(
          "Choose your starting point",
          "اختر نقطة البداية",
          "قاڵبێک هەڵبژێرە",
          "选择广告模板",
        )}
      </h1>
      <p className={s.hint}>
        {t(
          "A template replaces the headline, call to action, format and clip length. Check all claims before export.",
          "يغيّر القالب العنوان والدعوة للإجراء والمقاس والمدة. تحقق من المعلومات قبل التصدير.",
          "قاڵب سەردێڕ و بانگەواز و پێوەر و ماوە دەگۆڕێت. پێش داگرتن زانیارییەکان بپشکنە.",
          "选择模板会替换标题、行动号召、比例与时长。导出前请核对信息。",
        )}
      </p>
      <div className={s.group} onChange={() => show(12)}>
        <label>
          {t("Search", "بحث", "گەڕان", "搜索")}
          <input
            type="search"
            dir="auto"
            value={term}
            onChange={(e) => search(e.target.value)}
          />
        </label>
        <label>
          {t("Category", "الفئة", "پۆل", "分类")}
          <select value={group} onChange={(e) => category(e.target.value)}>
            <option value="">{all}</option>
            {Object.entries(categories).map(([id, name]) => (
              <option value={id} key={id}>
                {name}
              </option>
            ))}
          </select>
        </label>
        <label>
          {t("Format", "المقاس", "پێوەر", "比例")}
          <select
            dir="ltr"
            value={ratio}
            onChange={(e) => format(e.target.value)}
          >
            <option value="">{all}</option>
            <option>9:16</option>
            <option>16:9</option>
            <option>1:1</option>
          </select>
        </label>
        <label>
          {t("Video length", "مدة الفيديو", "ماوەی ڤیدیۆ", "视频时长")}
          <select value={duration} onChange={(e) => length(e.target.value)}>
            <option value="">{all}</option>
            <option value="0">{still}</option>
            {[5, 10, 15, 20, 30].map((v) => (
              <option key={v} value={v}>
                {v}s
              </option>
            ))}
          </select>
        </label>
      </div>
      <div className={s.line}>
        <button type="button" className={s.action} aria-pressed={iraqOnly}
          onClick={() => { setIraqOnly(!iraqOnly); show(12); }}>
          {iraqOnly ? "✓ " : ""}{t("Iraqi businesses", "مشاريع عراقية", "کاروباری عێراقی", "伊拉克商家")} · 24
        </button>
        <strong role="status">{rows.length} / {templates.length}</strong>
        <button
          className={s.action}
          type="button"
          onClick={() => {
            setIraqOnly(false);
            search("");
            category("");
            format("");
            length("");
            show(12);
          }}
        >
          {t("Clear filters", "مسح الفلاتر", "سڕینەوەی پاڵێوەر", "清空筛选")}
        </button>
      </div>
      <div className={s.gallery}>
        {rows.slice(0, count).map((row) => (
          <button
            type="button"
            key={row.id}
            aria-pressed={row.id === current}
            onClick={() => pick(row)}
          >
            <small>
              {categories[row.group as keyof typeof categories]} ·{" "}
              <bdi dir="ltr">{row.id}</bdi>
            </small>
            <b lang={language === "ku" ? "ckb" : language} dir="auto">
              {row.hook[language]}
            </b>
            <small dir="ltr">
              {row.ratio} · {row.seconds ? row.seconds + "s" : still}
            </small>
          </button>
        ))}
      </div>
      {count < rows.length && (
        <button
          type="button"
          className={s.action}
          onClick={() => show(count + 12)}
        >
          {t("More templates", "المزيد من القوالب", "قاڵبی زیاتر", "加载更多")}
        </button>
      )}
    </>
  );
}
