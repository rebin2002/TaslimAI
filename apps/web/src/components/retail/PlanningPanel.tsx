"use client";
import { useState } from "react";
import { remainingMargin } from "./margin";
import { inLanguage } from "./copy";
import s from "./Retail.module.css";

const tiers = [
  ["Pro", 9, 10000],
  ["Ultra", 19, 30000],
  ["Mega", 29, 60000],
  ["Business", 59, 150000],
] as const;
export function PlanningPanel({ pack }: { pack: string }) {
  const t = inLanguage(pack);
  const [values, set] = useState(["9", "10000", "0.25", "2.9", "0.30", "0"]);
  const hints = [
    t("Monthly USD", "شهرياً بالدولار", "دۆلاری مانگانە", "每月美元"),
    t("Credits", "الرصيد", "کرێدیت", "积分"),
    t(
      "AI cost per 1,000 credits ($)",
      "كلفة 1000 نقطة بالدولار",
      "تێچووی ١٠٠٠ کرێدیت بە دۆلار",
      "每千积分成本（美元）",
    ),
    t("Processing %", "رسوم المعالجة %", "ڕێژەی تێچوو %", "手续费 %"),
    t(
      "Fixed fee ($)",
      "رسوم ثابتة ($)",
      "تێچووی جێگیر ($)",
      "固定费用（美元）",
    ),
    t("Referral %", "نسبة الإحالة %", "ڕێژەی ڕەوانەکردن %", "推荐佣金 %"),
  ];
  const [price, credits, rate, percent, fixed, referral] = values.map((x) =>
    x.trim() ? Number(x) : NaN,
  );
  const result = Number.isInteger(credits)
    ? remainingMargin(price, credits, rate, percent, fixed, referral)
    : null;
  return (
    <details className={s.panel} data-plan-simulator="">
      <summary style={{ cursor: "pointer", fontWeight: 700 }}>
        {t(
          "Plan margins & referrals",
          "هوامش الاشتراك والإحالات",
          "قازانجی بەشداری و ڕەوانەکردن",
          "订阅利润与推荐佣金",
        )}
      </summary>
      <p className={s.hint}>
        {t(
          "Full credit use, one payment. Example fees exclude support, tax, refunds and storage. Nothing changes prices or sends payouts.",
          "استخدام كامل للرصيد ودفعة واحدة. الافتراضات لا تشمل الدعم والضرائب والاسترداد والتخزين. لا تغيير للأسعار ولا تحويلات.",
          "بەکارهێنانی تەواوی کرێدیت و یەک پارەدان. پاڵپشتی و باج و گەڕاندنەوە و هەڵگرتن لەخۆناگرێت. نرخ ناگۆڕێت و پارە نانێرێت.",
          "假设积分全部使用且付款一次。示例不含支持、税费、退款和存储。不修改价格或支付佣金。",
        )}
      </p>
      <div className={s.actions}>
        {tiers.map(([plan, price, credits]) => (
          <button
            className={s.action}
            type="button"
            key={plan}
            onClick={() =>
              set([String(price), String(credits), ...values.slice(2)])
            }
          >
            {plan}
          </button>
        ))}
      </div>
      <div className={s.group}>
        {hints.map((hint, i) => (
          <label key={i}>
            {hint}
            <input
              type="number"
              min={0}
              step={i === 1 ? 1 : "any"}
              value={values[i]}
              onChange={(e) =>
                set(values.map((x, j) => (j === i ? e.target.value : x)))
              }
            />
          </label>
        ))}
      </div>
      {result ? (
        <div className={s.metrics} role="status">
          <div>
            {t("AI cost", "تكلفة الذكاء", "تێچووی زیرەکی", "AI 成本")}
            <strong dir="ltr">${result.ai.toFixed(2)}</strong>
          </div>
          <div>
            {t("After fees", "بعد الرسوم", "دوای تێچوو", "扣费后")}
            <strong dir="ltr">{result.margin.toFixed(2)}%</strong>
          </div>
          <div>
            {t("After referral", "بعد الإحالة", "دوای ڕەوانەکردن", "扣佣后")}
            <strong dir="ltr">{result.after.toFixed(2)}%</strong>
          </div>
          <div>
            {t(
              "Room above 60%",
              "الفائض فوق 60%",
              "زیادە لەسەر ٦٠٪",
              "超过 60% 的空间",
            )}
            <strong dir="ltr">{result.headroom.toFixed(2)}%</strong>
          </div>
        </div>
      ) : (
        <p role="alert">
          {t(
            "Check amounts and percentages.",
            "راجع المبالغ والنسب.",
            "بڕ و ڕێژەکان بپشکنە.",
            "请核对金额和百分比。",
          )}
        </p>
      )}
    </details>
  );
}
