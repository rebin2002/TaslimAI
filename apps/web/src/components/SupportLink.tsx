"use client";
import Link from "next/link";
import { useLocale } from "./LocaleProvider";
import { inLanguage } from "./retail/copy";

export function SupportLink({ topic = "Account" }: { topic?: "Account" | "Billing" | "Product Ad" | "Movie Studio" }) {
  const { languagePackId } = useLocale();
  const t = inLanguage(languagePackId);
  return <Link className="secondary-button" href={"/support?topic=" + encodeURIComponent(topic)} target="_blank" rel="noopener noreferrer">
    {t("Help & support", "المساعدة والدعم", "یارمەتی و پشتگیری", "帮助与支持")} ↗
  </Link>;
}
