"use client";
import { useState } from "react";
import Link from "next/link";
import Image from "next/image";
import { ArrowUpRight, Clapperboard, Store, PanelsTopLeft } from "lucide-react";
import { useAuth } from "@/components/AuthProvider";
import { useLocale } from "@/components/LocaleProvider";
import { inLanguage, sampleArt } from "./copy";
import s from "./Retail.module.css";

export function RetailHome() {
  const { user } = useAuth();
  const { languagePackId } = useLocale();
  const t = inLanguage(languagePackId);
  const [selected, select] = useState(0);
  const [poster, show] = useState(true);
  const examples = [
    [
      t("Coffee", "قهوة", "قاوە", "咖啡"),
      t(
        "The first cup is yours.",
        "أول فنجان إلك.",
        "یەکەم فنجان بۆ تۆیە.",
        "第一杯，留给你。",
      ),
      "12,000 IQD",
    ],
    [
      t("Pistachios", "فستق", "فستق", "开心果"),
      t(
        "A handful to share.",
        "حفنة نشاركها سوا.",
        "مشتێک بۆ پێکەوە.",
        "一把好滋味，一起分享。",
      ),
      "8,500 IQD",
    ],
    [
      t("Mug", "كوب", "کوپ", "杯子"),
      t(
        "Make time for tea.",
        "خلّي وقت للشاي.",
        "کاتێک بۆ چا.",
        "留一点时间喝茶。",
      ),
      "6,000 IQD",
    ],
  ];
  const [label, title, price] = examples[selected];
  const target = (path: string) =>
    user ? path : "/login?next=" + encodeURIComponent(path);
  const ad = target("/create/product-ad");
  const paths = [
    {
      name: t("Create a video", "أنشئ فيديو", "ڤیدیۆ دروست بکە", "制作视频"),
      text: t(
        "Plan one clip or direct a full movie.",
        "خطّط لمقطع واحد أو أخرج فيلماً كاملاً.",
        "پلان بۆ کلیپێک دابنێ یان فیلمێکی تەواو دەرهێنە.",
        "规划单个镜头或制作完整影片。",
      ),
      icon: Clapperboard,
      href: target("/create/movie"),
    },
    {
      name: t(
        "Advertise my product",
        "أعلن عن منتجي",
        "ڕیکلام بۆ بەرهەمەکەم",
        "推广产品",
      ),
      text: t(
        "Choose from 124 templates and export a poster.",
        "اختر من 124 قالب وصدّر ملصقاً.",
        "لە ١٢٤ قاڵب هەڵبژێرە و پۆستەرەکەت دابگرە.",
        "从 124 个模板中选择并导出海报。",
      ),
      icon: Store,
      href: ad,
    },
    {
      name: t(
        "Grow my business",
        "طوّر مشروعي",
        "کارەکەم گەشە پێ بدە",
        "拓展业务",
      ),
      text: t(
        "Explore image, voice, research and presentation tools.",
        "استكشف أدوات الصور والصوت والبحث والعروض.",
        "ئامرازەکانی وێنە و دەنگ و توێژینەوە و پێشکەشکردن ببینە.",
        "探索图像、配音、研究和演示工具。",
      ),
      icon: PanelsTopLeft,
      href: target("/create"),
    },
  ];
  return (
    <section className={s.wrap} aria-labelledby="retail-heading">
      <div className={s.hero}>
        <div>
          <span className={s.kicker}>
            {t(
              "Product studio",
              "استوديو المنتجات",
              "ستۆدیۆی بەرهەم",
              "产品工作室",
            )}
          </span>
          <h1 id="retail-heading">
            {t(
              "One photo. An ad for every store.",
              "صورة واحدة. إعلان لكل متجر.",
              "یەک وێنە. ڕیکلامێک بۆ هەر فرۆشگایەک.",
              "一张照片，为每家门店制作广告。",
            )}
          </h1>
          <p>
            {t(
              "Keep your product and logo intact. Change the language, price or dealer, then download your poster.",
              "حافظ على صورة المنتج والشعار. غيّر اللغة أو السعر أو الموزع ثم نزّل الملصق.",
              "وێنەی بەرهەم و لۆگۆکەت بپارێزە. زمان، نرخ یان فرۆشیار بگۆڕە و پۆستەرەکەت دابگرە.",
              "保留产品原图和标志。更换语言、价格或经销商后下载海报。",
            )}
          </p>
          <Link prefetch={false} className={s.primary} href={ad}>
            {user
              ? t(
                  "Open Product Ad",
                  "افتح إعلان المنتج",
                  "ڕیکلامی بەرهەم بکەرەوە",
                  "打开产品广告",
                )
              : t(
                  "Sign in to create an ad",
                  "سجّل الدخول لإنشاء إعلان",
                  "بچۆ ژوورەوە بۆ دروستکردنی ڕیکلام",
                  "登录制作广告",
                )}{" "}
            <ArrowUpRight size={19} />
          </Link>
          <div className={s.line} style={{marginTop: 18}}>
            <Link className={s.action} href="/pricing">{t("Subscription prices", "أسعار الاشتراكات", "نرخی بەشداری", "订阅价格")}</Link>
            <Link className={s.action} href="/support">{t("Help & support", "المساعدة والدعم", "یارمەتی و پشتگیری", "帮助与支持")}</Link>
          </div>
        </div>
        <div className={s.sample}>
          <div className={s.line}>
            <b>
              {t(
                "Sample product price · IQD",
                "مثال لسعر منتج بالدينار",
                "نموونەی نرخی بەرهەم بە دینار",
                "商品示例价格 · 伊拉克第纳尔",
              )}
            </b>
            <button
              type="button"
              className={s.small}
              aria-pressed={poster}
              onClick={() => show(!poster)}
            >
              {poster
                ? t(
                    "View original",
                    "الصورة الأصلية",
                    "وێنەی سەرەکی",
                    "查看原图",
                  )
                : t("View poster", "اعرض الملصق", "پۆستەر ببینە", "查看海报")}
            </button>
          </div>
          <div className={s.art} aria-live="polite">
            <Image
              unoptimized
              src={"/retail/" + sampleArt[selected] + ".svg"}
              width={600}
              height={450}
              alt={label}
            />
            {poster && (
              <div>
                <strong>{title}</strong>
                <bdi dir="ltr">{price}</bdi>
              </div>
            )}
          </div>
          <div className={s.line}>
            {examples.map(([name], i) => (
              <button
                type="button"
                className={s.small}
                aria-pressed={i === selected}
                key={name}
                onClick={() => select(i)}
              >
                {name}
              </button>
            ))}
          </div>
        </div>
      </div>
      <div className={s.paths}>
        {paths.map(({ name, text, icon: Icon, href }) => (
          <Link prefetch={false} key={name} href={href}>
            <Icon size={25} />
            <strong>{name}</strong>
            <span>{text}</span>
          </Link>
        ))}
      </div>
    </section>
  );
}
