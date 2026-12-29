"use client";

import { useState } from "react";
import { useLocale } from "@/components/LocaleProvider";
import { useAuth } from "@/components/AuthProvider";
import { ProductAdInputWizard } from "@/components/ProductAdInputWizard";
import type { CampaignInput } from "./ProductAdInputWizard";
import { inLanguage } from "./retail/copy";
import { CampaignStudio } from "./retail/CampaignStudio";
import s from "./retail/Retail.module.css";

export function ProductAdInputWizardPage() {
  const { user, workspace, loading } = useAuth();
  if (loading || !user || !workspace) return null;
  return (
    <ProductDesk
      key={JSON.stringify([user.id, workspace.id])}
      user={user}
      workspace={workspace}
    />
  );
}

function ProductDesk({
  user,
  workspace,
}: {
  user: { id: string };
  workspace: { id: string };
}) {
  const { locale: baseLocale, languagePackId } = useLocale();
  const locale = languagePackId === "zh-CN" ? languagePackId : baseLocale;
  const t = inLanguage(languagePackId);
  const [tab, choose] = useState<"quick" | "templates" | "poster" | "cast">(
    "quick",
  );
  const [campaign, setCampaign] = useState<{
    initial?: CampaignInput;
    revision: number;
  } | null>(null);
  function open(next: typeof tab) {
    if (next !== "quick" && !campaign) setCampaign({ revision: 0 });
    choose(next);
  }
  const tabs = {
    quick: t("Quick draft", "مسودة سريعة", "ڕەشنووس", "快速草稿"),
    templates: t("124 templates", "124 قالب", "١٢٤ قاڵب", "124 个模板"),
    poster: t("Campaign", "الحملة", "کەمپین", "广告制作"),
    cast: t("Presenter", "المقدّم", "پێشکەشکار", "出镜人"),
  };
  return (
    <div className={s.wrap}>
      <div
        className={s.tabs}
        role="group"
        aria-label={t("Product ad", "إعلان منتج", "ڕیکلامی بەرهەم", "产品广告")}
      >
        {(Object.keys(tabs) as Array<keyof typeof tabs>).map((key) => (
          <button
            key={key}
            type="button"
            aria-pressed={key === tab}
            onClick={() => open(key)}
          >
            {tabs[key]}
          </button>
        ))}
      </div>
      <div hidden={tab !== "quick"}>
        <ProductAdInputWizard
          locale={locale} principal={{ userId: user.id, workspaceId: workspace.id }}
          continueAd={{
            label: t(
              "Use in campaign",
              "استخدم في الحملة",
              "بۆ کەمپین بەکاری بهێنە",
              "用于广告制作",
            ),
            open: (initial) => {
              if (
                campaign &&
                !window.confirm(
                  t(
                    "Replace the current campaign draft?",
                    "هل تريد استبدال مسودة الحملة الحالية؟",
                    "ڕەشنووسی کەمپینەکە بگۆڕیت؟",
                    "替换当前广告草稿？",
                  ),
                )
              )
                return;
              setCampaign({ initial, revision: (campaign?.revision ?? 0) + 1 });
              choose("poster");
            },
          }}
        />
      </div>
      {campaign && (
        <CampaignStudio
          key={campaign.revision}
          initial={campaign.initial}
          tab={tab}
          choose={choose}
        />
      )}
    </div>
  );
}
