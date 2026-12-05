"use client";

import { useState, type FormEvent } from "react";
import { ApiError } from "@/lib/api";
import { financeApi, type FinanceAccess, type FinancePermissions } from "@/lib/adminFinanceApi";
import { useLocale } from "./LocaleProvider";

const permissions = ["canView", "canReconcile", "canCreateDrafts"] as const;

export function AdminFinanceAccess({ recheck }: { recheck: () => void }) {
  const { t } = useLocale();
  const [email, setEmail] = useState("");
  const [account, setAccount] = useState<FinanceAccess | null>(null);
  const [changes, setChanges] = useState<FinancePermissions | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [saved, setSaved] = useState(false);

  function applyAccount(value: FinanceAccess) {
    setAccount(value);
    setChanges({ canView: value.canView, canReconcile: value.canReconcile, canCreateDrafts: value.canCreateDrafts });
  }

  async function lookup(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy) return;
    setAccount(null);
    setChanges(null);
    setError("");
    setSaved(false);
    setBusy(true);
    try { applyAccount(await financeApi.access(email.trim())); }
    catch (caught) {
      if (caught instanceof ApiError && [401, 403].includes(caught.status)) recheck();
      else setError(caught instanceof ApiError && caught.status === 404 ? "accountMissing" : "loadError");
    } finally { setBusy(false); }
  }

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!account || account.isOwner || !changes || busy) return;
    setBusy(true);
    setError("");
    setSaved(false);
    try {
      const previous = { canView: account.canView, canReconcile: account.canReconcile, canCreateDrafts: account.canCreateDrafts };
      const rights = account.isEligible ? changes : { canView: false, canReconcile: false, canCreateDrafts: false };
      const result = await financeApi.saveAccess(account.userId, rights, previous);
      applyAccount(result);
      setSaved(true);
    } catch (caught) {
      if (caught instanceof ApiError && [401, 403].includes(caught.status)) recheck();
      else setError(caught instanceof ApiError && caught.status === 409 ? "conflict" : "saveError");
    } finally { setBusy(false); }
  }

  function toggle(key: keyof FinancePermissions, enabled: boolean) {
    if (!changes) return;
    setChanges(key === "canView" && !enabled
      ? { canView: false, canReconcile: false, canCreateDrafts: false }
      : { ...changes, [key]: enabled, canView: enabled || changes.canView });
    setSaved(false);
  }

  return <section className="ui-panel finance-panel" aria-labelledby="finance-access-title">
    <h2 id="finance-access-title">{t("finance.access")}</h2>
    <form onSubmit={lookup} className="finance-form">
      <label>{t("finance.accountEmail")}<input type="email" value={email} disabled={busy} required onChange={event => {
        setEmail(event.target.value);
        setAccount(null);
        setChanges(null);
        setError("");
        setSaved(false);
      }} /></label>
      <button className="secondary-button" type="submit" disabled={busy}>{t("finance.find")}</button>
    </form>
    {account && changes && <form onSubmit={save}>
      <fieldset className="finance-form" disabled={busy || account.isOwner}>
        <legend><bdi>{account.email}</bdi></legend>
        {permissions.map(key => <label className="finance-check" key={key}>
          <input type="checkbox" disabled={!account.isEligible} checked={changes[key]} onChange={event => toggle(key, event.target.checked)} />
          {t(`finance.${key}`)}
        </label>)}
        {!account.isOwner && <button type="submit" className="primary-button" disabled={account.isEligible ? permissions.every(key => changes[key] === account[key]) : !permissions.some(key => account[key])}>
          {t(account.isEligible ? "finance.saveAccess" : "finance.revokeAccess")}
        </button>}
      </fieldset>
      {account.isOwner && <p>{t("finance.owner")}</p>}
    </form>}
    {error && <p className="form-error" role="alert">{t(`finance.${error}`)}</p>}
    {saved && <p role="status">{t("finance.accessSaved")}</p>}
  </section>;
}
