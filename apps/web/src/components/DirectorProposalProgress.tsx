"use client";

import { useEffect, useState } from "react";
import { useLocale } from "@/components/LocaleProvider";
import { RotateCcw } from "lucide-react";

export function RetryProposalLabel() {
  const { locale } = useLocale();
  return <>{locale === "ar" ? "إعادة المحاولة" : locale === "ku" ? "دووبارە هەوڵ بدەوە" : "Retry proposal"}</>;
}

export function DirectorProposalProgress() {
  const [seconds, setSeconds] = useState(0);
  const { locale } = useLocale();
  useEffect(() => {
    const start = Date.now();
    const timer = window.setInterval(() => setSeconds(Math.floor((Date.now() - start) / 1000)), 1000);
    return () => window.clearInterval(timer);
  }, []);
  const label = locale === "ar" ? "جارٍ إعداد المقترح" : locale === "ku" ? "پێشنیارەکە ئامادە دەکرێت" : "Preparing proposal";
  return <>
    <RotateCcw aria-hidden="true" size={14} className="movie-director-spin" />
    <span role="status">{label}…</span>
    <bdi role="timer" dir="ltr">{Math.floor(seconds / 60)}:{String(seconds % 60).padStart(2, "0")}</bdi>
  </>;
}
