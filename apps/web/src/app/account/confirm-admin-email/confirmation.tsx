"use client";

import Link from "next/link";
import styles from "@/components/AdminAccessNotice.module.css";
import { useLayoutEffect, useRef, useState } from "react";
import { useAuth } from "@/components/AuthProvider";
import { useLocale } from "@/components/LocaleProvider";
import { api, ApiError } from "@/lib/api";

export function AdminEmailConfirmation() {
  const { user, loading } = useAuth();
  const { t } = useLocale();
  const token = useRef("");
  const [ready, setReady] = useState(false);
  const [stage, setStage] = useState<"ready" | "submitting" | "done" | "signIn" | "invalid" | "retry">("ready");
  const inFlight = useRef(false);

  useLayoutEffect(() => {
    // AuthProvider remounts the page when bootstrap resolves to a signed-in identity.
    // Read the fragment only in the settled tree and remove it before painting.
    if (loading || ready) return;
    const values = new URLSearchParams(window.location.hash.slice(1)).getAll("token");
    window.history.replaceState(window.history.state, "", window.location.pathname);
    if (values.length === 1 && /^[A-Za-z0-9_-]{1,4096}$/.test(values[0])) token.current = values[0];
    // eslint-disable-next-line react-hooks/set-state-in-effect -- publish the outcome of reading and scrubbing the browser URL.
    setReady(true);
    if (!token.current) setStage("invalid");
  }, [loading, ready]);

  async function confirm() {
    if (inFlight.current || !user || !token.current) return;
    inFlight.current = true;
    setStage("submitting");
    try {
      await api.confirmAdminEmail(token.current);
      token.current = "";
      setStage("done");
    } catch (error) {
      if (error instanceof ApiError && error.status === 401) {
        token.current = "";
        setStage("signIn");
      } else if (error instanceof ApiError && error.code === "ADMIN_EMAIL_CONFIRMATION_INVALID") {
        token.current = "";
        setStage("invalid");
      } else {
        setStage("retry");
      }
    } finally {
      inFlight.current = false;
    }
  }

  const showSignIn = !user || stage === "signIn";
  const confirmed = stage === "done" || user?.isAdmin === true;

  return (
    <section className={styles.frame} aria-labelledby="confirm-admin-email-heading">
      <div className={`ui-panel ${styles.message}`}>
        <h1 id="confirm-admin-email-heading">{t("adminEmail.title")}</h1>
        {!ready || loading ? (
          <p role="status">{t("auth.sessionChecking")}</p>
        ) : confirmed ? (
          <>
            <p role="status">{t(stage === "done" ? "adminEmail.success" : "adminEmail.already", { email: user?.email ?? "" })}</p>
            <Link className="primary-button" href="/account/admin" prefetch={false}>{t("adminEmail.open")}</Link>
          </>
        ) : showSignIn ? (
          <>
            <p>{t("adminEmail.signInHint")}</p>
            <Link className="primary-button" href="/login">{t("auth.signIn")}</Link>
          </>
        ) : stage === "invalid" ? (
          <p role="alert">{t("adminEmail.invalid")}</p>
        ) : (
          <>
            <p>{t("adminEmail.account", { email: user.email })}</p>
            {stage === "retry" && <p role="alert">{t("auth.serverUnavailable")}</p>}
            <button type="button" className="primary-button" disabled={stage === "submitting"} onClick={confirm}>
              {t(stage === "submitting" ? "auth.working" : "adminEmail.confirm")}
            </button>
          </>
        )}
      </div>
    </section>
  );
}
