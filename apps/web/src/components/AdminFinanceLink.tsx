"use client";

import { useEffect, useState } from "react";
import Link from "next/link";
import { Wallet } from "lucide-react";
import { financeApi } from "@/lib/adminFinanceApi";
import { useLocale } from "./LocaleProvider";
import { AdminWorkspaceLink } from "./AdminWorkspaceLink";

export function AdminFinanceLink({ presentation = "account" }: { presentation?: "account" | "workspace" }) {
  const { t } = useLocale();
  const [canView, setCanView] = useState(false);

  useEffect(() => {
    const controller = new AbortController();
    financeApi.capabilities(controller.signal).then(result => {
      if (!controller.signal.aborted) setCanView(result.canView);
    }).catch(() => { /* Other admin tools remain available when Finance cannot be loaded. */ });
    return () => controller.abort();
  }, []);

  if (!canView) return null;
  if (presentation === "workspace") {
    return <AdminWorkspaceLink href="/account/admin/finance" icon={Wallet} tone="finance"
      title={t("finance.title")} description={t("admin.centerFinanceDescription")} />;
  }
  return <div className="account-card usage-link-card">
    <p>{t("finance.description")}</p>
    <Link className="secondary-button" href="/account/admin/finance">
      <Wallet size={16} aria-hidden="true" /> {t("finance.title")}
    </Link>
  </div>;
}
