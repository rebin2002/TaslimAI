"use client";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { useState } from "react";
import { request } from "@/lib/api";
import { useAuth } from "./AuthProvider";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";
import s from "./retail/Retail.module.css";

export function SupportCenter() {
  const { languagePackId } = useLocale();
  const t = inLanguage(languagePackId);
  const { user } = useAuth();
  const topic = useSearchParams().get("topic");
  const topics = [
    ["Movie Studio", t("Movie Studio","استوديو الأفلام","ستۆدیۆی فیلم","电影工作室")],
    ["Product Ad", t("Product Ad","إعلان المنتج","ڕیکلامی بەرهەم","商品广告")],
    ["Billing", t("Billing","الفوترة","پسووڵە","账单")],
    ["Account", t("Account","الحساب","هەژمار","账户")],
    ["Other", t("Other","أخرى","هی تر","其他")],
  ];
  return <section className={s.wrap}>
    <h1>{t("Help & support","المساعدة والدعم","یارمەتی و پشتگیری","帮助与支持")}</h1>
    <div className={s.panel}>
      <h2>{t("Request help","طلب مساعدة","داوای یارمەتی","请求帮助")}</h2>
      {user ? <Contact key={user.id} topics={topics} topic={topic} /> :
        <Link className={s.primary} href={"/login?next=" + encodeURIComponent("/support")}>
          {t("Sign in to request help","سجّل الدخول لطلب المساعدة","بۆ داوای یارمەتی بچۆ ژوورەوە","登录后请求帮助")}
        </Link>}
    </div>
    <h2>{topics[0][1]}</h2>
    <p>{t("For each speaker, check the exact words and timing. Play sample demonstrates the voice. Generate and listen to each line, then approve and select the take. Review the cost only after every line fits.",
      "راجع كلمات كل متحدث وتوقيتها. العينة تعرض الصوت فقط. أنشئ كل جملة واستمع إليها ثم اعتمد التسجيل واختره. راجع التكلفة بعد التأكد من ملاءمة المدة.",
      "دەق و کاتی هەر قسەکەرێک بپشکنە. نموونە تەنها دەنگ پیشان دەدات. هەر دێڕێک دروست بکە و گوێی لێ بگرە، پاشان پەسەندی بکە و هەڵیبژێرە. پاش دڵنیابوون لە کات، تێچوو بپشکنە.",
      "逐句核对文字与时长。试听只展示音色。生成并听完每句台词，确认并选用录音。确保时长合适后再核对费用。")}</p>
    <h2>{topics[1][1]}</h2>
    <p>{t("Save a draft before leaving. Open the draft file to restore your text, then add your images again.",
      "احفظ المسودة قبل المغادرة. افتح الملف لاستعادة النص ثم أرفق الصور مجدداً.",
      "پێش دەرچوون ڕەشنووسەکە پاشەکەوت بکە. فایلەکە بکەرەوە و وێنەکان دووبارە دابنێ.",
      "离开前保存草稿。打开草稿文件恢复文字，再重新添加图片。")}</p>
    <h2>{topics[2][1]}</h2>
    <p>{t("If a request times out, check Activity and your balance before trying again.",
      "إذا انتهت المهلة فراجع النشاط والرصيد قبل تكرار الطلب.",
      "ئەگەر کاتی داواکاری بەسەرچوو، پێش دووبارەکردنەوە چالاکی و باڵانس بپشکنە.",
      "如果请求超时，请先检查活动和余额，再决定是否重试。")}</p>
    <div className={s.actions}>
      <Link className={s.action} href="/pricing">{t("Prices","الأسعار","نرخەکان","价格")}</Link>
      {user && <><Link className={s.action} href="/activity">{t("Activity","النشاط","چالاکی","活动")}</Link>
      <Link className={s.action} href="/account/billing">{topics[2][1]}</Link></>}
    </div>
  </section>;
}

function Contact({topics, topic}: {topics: string[][]; topic: string | null}) {
  const { languagePackId } = useLocale();
  const t = inLanguage(languagePackId);
  const [value, select] = useState(topics.find(([id]) => id === topic)?.[0] ?? "Account");
  const [state, setState] = useState<"ready" | "pending" | "sent" | "failed">("ready");
  async function submit() {
    setState("pending");
    try {
      const result = await request<{received:boolean}>("/api/support", {method:"POST", body:JSON.stringify({topic:value})},true);
      setState(result.received ? "sent" : "failed");
    } catch { setState("failed"); }
  }
  return <>
    <p>{t("Send the topic and your verified email or account ID to Taslim support. No files or prompts are included. One request per topic per day.",
      "أرسل الموضوع وبريدك الموثّق أو معرّف الحساب إلى دعم تسليم دون ملفات أو نصوص. طلب واحد لكل موضوع يومياً.",
      "بابەت و ئیمەیڵی پشتڕاستکراو یان ناسنامەی هەژمارەکەت بۆ پشتگیری تەسلیم بنێرە. هیچ فایل یان دەقێک نانێردرێت. ڕۆژانە یەک داواکاری بۆ هەر بابەتێک.",
      "将问题类型及已验证邮箱或账户 ID 发送给支持团队，不含文件或提示词。每个主题每天一次。")}</p>
    <div className={s.actions}>
      <label>{t("Topic","الموضوع","بابەت","问题类型")}
        <select value={value} disabled={state==="pending"} onChange={e=>{select(e.target.value);setState("ready");}}>
          {topics.map(([id,name]) => <option key={id} value={id}>{name}</option>)}
        </select>
      </label>
      <button className={s.primary} type="button" disabled={state==="pending" || state==="sent"} onClick={submit}>
        {t("Send request","إرسال الطلب","ناردنی داواکاری","提交请求")}
      </button>
    </div>
    {state==="sent" && <p role="status">{t("Request received.","تم استلام الطلب.","داواکاری وەرگیرا.","已收到请求。")}</p>}
    {state==="failed" && <p role="alert">{t("Unable to confirm delivery. Try again later.","تعذر تأكيد الإرسال. حاول لاحقاً.","ناردن پشتڕاست نەکرایەوە. دواتر هەوڵ بدە.","无法确认提交成功，请稍后重试。")}</p>}
  </>;
}
