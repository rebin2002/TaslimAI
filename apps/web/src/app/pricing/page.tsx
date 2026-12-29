"use client";
import { useEffect, useState } from "react";
import { useLocale } from "@/components/LocaleProvider";
import { inLanguage } from "@/components/retail/copy";
import { SupportLink } from "@/components/SupportLink";
import { API_URL } from "@/lib/apiBase";
import type { BillingPlan } from "@/lib/api";
import s from "@/components/retail/Retail.module.css";

export default function PricingPage() {
  const { languagePackId } = useLocale();
  const t = inLanguage(languagePackId);
  const locale = languagePackId === "ku" ? "ckb-IQ" : languagePackId;
  const [plans, setPlans] = useState<BillingPlan[] | null>(null);
  const [attempt, retry] = useState(0);
  useEffect(() => {
    const ctl = new AbortController();
    fetch(API_URL + "/api/public/plans", { credentials:"omit", cache:"no-store", signal:ctl.signal })
      .then(async (response) => {
        if (!response.ok) throw new Error();
        const items = await response.json();
        if (!Array.isArray(items) || !items.every(p => typeof p.name === "string" && typeof p.code === "string" &&
          Number.isFinite(p.monthlyPriceUsd) && Number.isFinite(p.monthlyCreditAllowance))) throw new Error();
        if (!ctl.signal.aborted) setPlans(items);
      })
      .catch(() => { if (!ctl.signal.aborted) setPlans([]); });
    return () => ctl.abort();
  }, [attempt]);
  const money = new Intl.NumberFormat(locale, {style:"currency", currency:"USD", currencyDisplay:"code"});
  return <section className={s.wrap}>
    <h1>{t("Subscription prices","أسعار الاشتراكات","نرخی بەشداری","订阅价格")}</h1>
    <p>{t("Monthly prices in US dollars. Product prices in the sample ads are examples only.",
      "الأسعار الشهرية بالدولار الأمريكي. أسعار المنتجات في الإعلانات التجريبية أمثلة فقط.",
      "نرخی مانگانە بە دۆلاری ئەمریکییە. نرخی بەرهەمەکانی ڕیکلامەکان تەنها نموونەیە.",
      "订阅按月以美元计价。广告中的商品价格仅为示例。")}</p>
    {!plans ? <p role="status">{t("Loading plans…","جارٍ تحميل الخطط…","پلانەکان بار دەکرێن…","正在加载方案…")}</p>
    : !plans.length ? <div role="alert">
      <p>{t("Prices are temporarily unavailable.","الأسعار غير متاحة مؤقتاً.","نرخەکان کاتێکی کورت بەردەست نین.","价格暂不可用。")}</p>
      <button type="button" className={s.action} onClick={() => {setPlans(null); retry(attempt + 1);}}>{t("Try again","أعد المحاولة","دووبارە هەوڵ بدە","重试")}</button>
    </div> : <div className={s.gallery}>
      {plans.map(plan => <article className={s.panel} key={plan.code}>
        <h2 dir="auto">{plan.name}</h2>
        <strong><bdi>{money.format(plan.monthlyPriceUsd)}</bdi> / {t("month","شهر","مانگ","月")}</strong>
        <p>{new Intl.NumberFormat(locale).format(plan.monthlyCreditAllowance)} {t("credits per month","رصيد شهري","کرێدیت لە مانگێکدا","每月积分")}</p>
      </article>)}
    </div>}
    <p>{t("Paid checkout is currently closed.","الاشتراك المدفوع غير متاح حالياً.","بەشداریی پارەدان ئێستا داخراوە.","付费订阅暂未开放。")}</p>
    <SupportLink topic="Billing" />
  </section>;
}
