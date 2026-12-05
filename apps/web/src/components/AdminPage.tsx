"use client";

import Link from "next/link";
import styles from "@/components/AdminAccessNotice.module.css";
import { useEffect, useState } from "react";
import { ShieldAlert } from "lucide-react";
import { usePathname, useRouter } from "next/navigation";
import { useAuth } from "@/components/AuthProvider";
import { ADMIN_PAGE_AUTH_TIMEOUT_MS, adminPageAccess } from "../lib/adminAccess";

export function AdminPage({ children }: Readonly<{ children: React.ReactNode }>) {
  const { user, loading } = useAuth();
  const pathname = usePathname();
  const router = useRouter();
  const [authTimedOut, setAuthTimedOut] = useState(false);

  useEffect(() => {
    if (!loading) return;
    const timeout = window.setTimeout(() => setAuthTimedOut(true), ADMIN_PAGE_AUTH_TIMEOUT_MS);
    return () => window.clearTimeout(timeout);
  }, [loading]);

  const access = adminPageAccess(loading, Boolean(user), Boolean(user?.isAdmin), loading && authTimedOut);

  useEffect(() => {
    if (access === "unauthenticated") router.replace(`/login?next=${encodeURIComponent(pathname)}`);
  }, [access, pathname, router]);

  if (access === "loading" || access === "unauthenticated") {
    return <div className="loading-state" role="status" aria-label="Checking administrator access" aria-busy="true"><span className="loading-spinner" /></div>;
  }

  if (access === "forbidden") {
    return <section className={styles.frame} aria-labelledby="admin-access-title">
      <div className={`ui-panel ${styles.message}`}>
        <ShieldAlert size={24} aria-hidden="true" />
        <h1 id="admin-access-title">Administrator access required</h1>
        <p>This internal operations area is available only to active Taslim administrators. No operations data has been loaded.</p>
        <Link className="primary-button" href="/account">Return to account</Link>
      </div>
    </section>;
  }

  return <>{children}</>;
}
