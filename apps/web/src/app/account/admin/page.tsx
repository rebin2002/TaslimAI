"use client";

import Link from "next/link";
import { Activity, ChartNoAxesColumnIncreasing, UserRound } from "lucide-react";
import { AdminFinanceLink } from "@/components/AdminFinanceLink";
import { AdminPage } from "@/components/AdminPage";
import { AdminWorkspaceLink } from "@/components/AdminWorkspaceLink";
import { useAuth } from "@/components/AuthProvider";
import { useLocale } from "@/components/LocaleProvider";
import { SignupOtpPanel } from "@/components/SignupOtpPanel";
import { ProviderRoutingPanel } from "@/components/ProviderRoutingPanel";
import { MusicMarginSetting } from "@/components/MusicMarginSetting";
import { MusicOwnerAccountingAudit } from "@/components/MusicOwnerAccountingAudit";
import "./admin-center.css";

export default function AdminCenterPage() {
  const { t } = useLocale();
  const { user } = useAuth();

  return (
    <AdminPage>
      <section className="admin-center" aria-labelledby="admin-center-title">
        <header className="ui-hero ui-hero--overview admin-center-header">
          <div className="admin-center-heading">
            <Link className="admin-center-return" href="/account">
              <UserRound size={15} aria-hidden="true" />{t("admin.backAccount")}
            </Link>
            <h1 id="admin-center-title">{t("admin.center")}</h1>
            <p>{t("admin.centerIntro")}</p>
          </div>
        </header>

        <nav className="admin-workspaces" aria-labelledby="admin-workspaces-title">
          <h2 id="admin-workspaces-title">{t("admin.centerWorkspaces")}</h2>
          <div className="admin-workspace-grid">
            <AdminWorkspaceLink href="/account/admin/usage" icon={ChartNoAxesColumnIncreasing} tone="usage"
              title={t("admin.centerUsage")} description={t("admin.centerUsageDescription")} />
            <AdminWorkspaceLink href="/account/admin/operations" icon={Activity} tone="operations"
              title={t("admin.centerOperations")} description={t("admin.centerOperationsDescription")} />
            {user?.isAdmin && <AdminFinanceLink presentation="workspace" key={user.id} />}
          </div>
        </nav>

        {user?.isAdmin && <>
          <SignupOtpPanel key={`signup-otp-${user.id}`} />
          <ProviderRoutingPanel key={`routing-${user.id}`} />
          <MusicMarginSetting key={`margin-${user.id}`} />
          <MusicOwnerAccountingAudit key={`audit-${user.id}`} />
        </>}
      </section>
    </AdminPage>
  );
}
