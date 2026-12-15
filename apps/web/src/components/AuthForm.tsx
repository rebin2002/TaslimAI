"use client";

import { Phone, KeyRound } from "lucide-react";
import { phoneRegistrationCopy, asciiDigits } from "./phoneRegistrationCopy";
import phoneStyle from "./PhoneRegistration.module.css";
import Link from "next/link";
import { FormEvent, useEffect, useMemo, useState } from "react";
import { ArrowLeft, ArrowRight, Check, CircleAlert, Eye, EyeOff, Languages, LockKeyhole, Mail, UserRound } from "lucide-react";
import { useLocale } from "@/components/LocaleProvider";
import { useAuth } from "@/components/AuthProvider";
import { api, ApiError, type PasswordPolicy } from "@/lib/api";
import { getPasswordRecoveryAvailability } from "@/lib/passwordRecoveryAvailability";
import { getAuthErrorTranslationKey } from "@/lib/authErrors";
import { authSuccessPath } from "@/lib/authRedirect";
import { BrandMark } from "@/components/BrandMark";
import { languagePackDirection } from "@/lib/languagePackRegistry";

type PasswordRequirement = { code: string; label: string; satisfied: boolean };

// This mirrors the server's configured IdentityOptions.Password values only for
// the first paint. The API policy endpoint replaces it as soon as it responds.
const initialPasswordPolicy: PasswordPolicy = {
  requiredLength: 10,
  requireUppercase: true,
  requireLowercase: true,
  requireDigit: true,
  requireNonAlphanumeric: true,
  requiredUniqueChars: 1,
};

export function AuthForm({ mode, nextPath = null }: Readonly<{ mode: "login" | "register"; nextPath?: string | null }>) {
  const { t, languagePackId, languagePackIds, languagePackNames, setLanguagePack } = useLocale();
  const { signIn, register } = useAuth();
  const [displayName, setDisplayName] = useState("");
  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [confirmPassword, setConfirmPassword] = useState("");
  const [showPassword, setShowPassword] = useState(false);
  const [passwordPolicy, setPasswordPolicy] = useState<PasswordPolicy>(initialPasswordPolicy);
  const [error, setError] = useState("");
  const [passwordErrors, setPasswordErrors] = useState<string[]>([]);
  const [submitting, setSubmitting] = useState(false);
  const [recoveryAvailable, setRecoveryAvailable] = useState(false);
  const isRegister = mode === "register";
  const copy = phoneRegistrationCopy(languagePackId);
  const needsPhone = isRegister && passwordPolicy.phoneRequired === true;
  const [phone, setPhone] = useState("");
  const [challenge, setChallenge] = useState("");
  const [code, setCode] = useState("");
  const [sending, setSending] = useState(false);
  const [seconds, setSeconds] = useState(0);

  function resetCode() {
    setChallenge("");
    setCode("");
    setError("");
  }

  useEffect(() => {
    if (seconds <= 0) return;
    const timer = window.setTimeout(() => setSeconds(seconds - 1), 1000);
    return () => window.clearTimeout(timer);
  }, [seconds]);

  async function sendCode() {
    if (sending || seconds || !passwordPolicy.phoneAvailable || submitting) return;
    if (!/^\+/.test(phone.trim())) { setError(copy.invalid); return; }
    setSending(true);
    setError("");
    try {
      const result = await api.sendRegistrationCode(phone.trim(), email.trim());
      setCode("");
      setChallenge(result.challengeId);
      setSeconds(60);
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 429) setError(copy.limited);
      else if (cause instanceof ApiError && cause.code === "PHONE_INVALID") setError(copy.invalid);
      else if (cause instanceof ApiError && cause.code === "VALIDATION_ERROR") setError(t("auth.validationError"));
      else setError(copy.unavailable);
    } finally { setSending(false); }
  }

  useEffect(() => {
    if (isRegister) return;
    let active = true;
    void getPasswordRecoveryAvailability()
      .then(({ available }) => { if (active) setRecoveryAvailable(available === true); })
      .catch(() => { if (active) setRecoveryAvailable(false); });
    return () => { active = false; };
  }, [isRegister]);

  useEffect(() => {
    let active = true;
    void api.passwordPolicy().then((policy) => { if (active) setPasswordPolicy(policy); }).catch(() => undefined);
    return () => { active = false; };
  }, []);

  const requirements = useMemo<PasswordRequirement[]>(() => {
    const next: PasswordRequirement[] = [
      { code: "PASSWORD_TOO_SHORT", label: t("auth.passwordRequirementLength", { count: String(passwordPolicy.requiredLength) }), satisfied: password.length >= passwordPolicy.requiredLength },
    ];
    if (passwordPolicy.requireUppercase) next.push({ code: "PASSWORD_REQUIRES_UPPERCASE", label: t("auth.passwordRequirementUppercase"), satisfied: /[A-Z]/.test(password) });
    if (passwordPolicy.requireLowercase) next.push({ code: "PASSWORD_REQUIRES_LOWERCASE", label: t("auth.passwordRequirementLowercase"), satisfied: /[a-z]/.test(password) });
    if (passwordPolicy.requireDigit) next.push({ code: "PASSWORD_REQUIRES_DIGIT", label: t("auth.passwordRequirementDigit"), satisfied: /\d/.test(password) });
    if (passwordPolicy.requireNonAlphanumeric) next.push({ code: "PASSWORD_REQUIRES_NON_ALPHANUMERIC", label: t("auth.passwordRequirementSymbol"), satisfied: /[^a-zA-Z0-9]/.test(password) });
    if (passwordPolicy.requiredUniqueChars > 1) next.push({ code: "PASSWORD_REQUIRES_UNIQUE_CHARS", label: t("auth.passwordRequirementUnique", { count: String(passwordPolicy.requiredUniqueChars) }), satisfied: new Set(password).size >= passwordPolicy.requiredUniqueChars });
    return next;
  }, [password, passwordPolicy, t]);

  const passwordValid = requirements.every((requirement) => requirement.satisfied);
  const missingPasswordCodes = requirements.filter((requirement) => !requirement.satisfied).map((requirement) => requirement.code);

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setError("");
    setPasswordErrors([]);
    if (submitting || sending) return;
    if (needsPhone && (!passwordPolicy.phoneAvailable || !challenge || code.length !== 6)) return;
    if (isRegister && !passwordValid) { setPasswordErrors(missingPasswordCodes); return; }
    if (isRegister && password !== confirmPassword) { setError(t("auth.passwordMismatch")); return; }
    setSubmitting(true);
    try {
      if (isRegister) await register({ displayName, email, password, preferredLanguage: languagePackId,
        ...(needsPhone ? { phone: phone.trim(), challengeId: challenge, verificationCode: code } : {}) });
      else {
        const redirectTo = authSuccessPath(nextPath);
        await signIn({ email, password }, redirectTo ?? undefined);
      }
    } catch (caught) {
      if (caught instanceof ApiError && caught.fields?.password) setPasswordErrors(caught.fields.password);
      else if (caught instanceof ApiError && caught.code === "PHONE_CODE_INVALID") setError(copy.rejected);
      else if (caught instanceof ApiError && caught.code === "PHONE_UNAVAILABLE") setError(copy.unavailable);
      else if (caught instanceof ApiError && caught.status === 429) setError(copy.limited);
      else setError(t(getAuthErrorTranslationKey(caught)));
    } finally { setSubmitting(false); }
  }

  function passwordErrorLabel(code: string) {
    const labels: Record<string, string> = {
      PASSWORD_TOO_SHORT: t("auth.passwordRequirementLength", { count: String(passwordPolicy.requiredLength) }),
      PASSWORD_REQUIRES_UPPERCASE: t("auth.passwordRequirementUppercase"),
      PASSWORD_REQUIRES_LOWERCASE: t("auth.passwordRequirementLowercase"),
      PASSWORD_REQUIRES_DIGIT: t("auth.passwordRequirementDigit"),
      PASSWORD_REQUIRES_NON_ALPHANUMERIC: t("auth.passwordRequirementSymbol"),
      PASSWORD_REQUIRES_UNIQUE_CHARS: t("auth.passwordRequirementUnique", { count: String(passwordPolicy.requiredUniqueChars) }),
    };
    return labels[code] ?? t("auth.passwordRequirementsInvalid");
  }

  return (
    <div className="auth-page">
      <div className="auth-backdrop"><span /><span /><span /></div>
      <div className="auth-panel">
        <div className="auth-header"><BrandMark /><label className="auth-language"><Languages size={14} /><select value={languagePackId} onChange={(event) => setLanguagePack(event.target.value)} dir="ltr">{languagePackIds.map((item) => <option key={item} value={item}>{languagePackNames[item]}</option>)}</select></label></div>
        <div className="auth-intro"><p className="section-eyebrow">{t("auth.eyebrow")}</p><h1>{isRegister ? t("auth.registerTitle") : t("auth.loginTitle")}</h1><p>{isRegister ? t("auth.registerSubtitle") : t("auth.loginSubtitle")}</p></div>
        <form className="auth-form" onSubmit={submit} dir={languagePackDirection(languagePackId)}>
          {isRegister && <label><span>{t("auth.displayName")}</span><div className="input-shell"><UserRound size={17} aria-hidden="true" /><input required minLength={2} maxLength={120} value={displayName} onChange={(event) => setDisplayName(event.target.value)} autoComplete="name" dir="auto" /></div></label>}
          <label><span>{t("auth.email")}</span><div className="input-shell"><Mail size={17} aria-hidden="true" /><input required type="email" value={email} disabled={sending || submitting} onChange={(event) => { setEmail(event.target.value); if (needsPhone) resetCode(); }} autoComplete="email" dir="ltr" /></div></label>
          {needsPhone && (passwordPolicy.phoneAvailable ? (
            <div className={phoneStyle.fields}>
              <label><span>{copy.phone}</span>
                <div className="input-shell"><Phone size={17} aria-hidden="true" />
                  <input type="tel" autoComplete="tel" placeholder="+964 7XX XXX XXXX" dir="ltr"
                    required maxLength={40} value={phone} disabled={sending || submitting} aria-describedby="phone-hint"
                    onChange={event => { setPhone(asciiDigits(event.target.value)); resetCode(); }} />
                </div>
              </label>
              <p id="phone-hint">{copy.hint}</p>
              <button className={phoneStyle.send} type="button" disabled={sending || submitting || seconds > 0 || !email.trim() || !phone.trim()}
                onClick={() => void sendCode()}>
                {sending ? t("auth.working") : seconds ? <>{copy.wait} <bdi>0:{String(seconds).padStart(2, "0")}</bdi></> : challenge ? copy.resend : copy.send}
              </button>
              {challenge && <>
                <p role="status">{copy.sent}</p>
                <label><span>{copy.code}</span>
                  <div className="input-shell"><KeyRound size={17} aria-hidden="true" />
                    <input className={phoneStyle.code} dir="ltr" type="text" inputMode="numeric" autoComplete="one-time-code"
                      maxLength={6} required pattern="[0-9]{6}" value={code} disabled={submitting || sending}
                      onChange={event => setCode(asciiDigits(event.target.value).replace(/\D/g, "").slice(0, 6))} />
                  </div>
                </label>
              </>}
            </div>
          ) : <div role="alert" className="form-error">{copy.unavailable}</div>)}
          <div className="auth-password-field">
            <label className={passwordErrors.length > 0 ? "has-field-error" : ""}><span>{t("auth.password")}</span><div className="input-shell"><LockKeyhole size={17} aria-hidden="true" /><input required minLength={isRegister ? 1 : undefined} type={showPassword ? "text" : "password"} value={password} onChange={(event) => { setPassword(event.target.value); setPasswordErrors([]); }} autoComplete={isRegister ? "new-password" : "current-password"} aria-describedby={isRegister ? "password-requirements" : undefined} dir="ltr" /><button type="button" className="password-toggle" onClick={() => setShowPassword((value) => !value)} aria-label={t("auth.showPassword")}>{showPassword ? <EyeOff size={16} aria-hidden="true" /> : <Eye size={16} aria-hidden="true" />}</button></div>{isRegister && <div className="password-requirements" id="password-requirements" aria-live="polite"><strong>{t("auth.passwordRequirementsTitle")}</strong>{requirements.map((requirement) => <span className={requirement.satisfied ? "is-satisfied" : "is-missing"} key={requirement.code}>{requirement.satisfied ? <Check size={13} aria-hidden="true" /> : <CircleAlert size={13} aria-hidden="true" />}{requirement.label}</span>)}</div>}{passwordErrors.length > 0 && <div className="field-errors" role="alert">{passwordErrors.map((code) => <span key={code}><CircleAlert size={13} aria-hidden="true" />{passwordErrorLabel(code)}</span>)}</div>}</label>
            {!isRegister && recoveryAvailable && (
              <Link className="auth-forgot" href="/forgot-password">{t("auth.forgotPassword")}</Link>
            )}
          </div>
          {isRegister && <label><span>{t("auth.confirmPassword")}</span><div className="input-shell"><LockKeyhole size={17} aria-hidden="true" /><input required type={showPassword ? "text" : "password"} value={confirmPassword} onChange={(event) => setConfirmPassword(event.target.value)} autoComplete="new-password" dir="ltr" /></div></label>}
          {error && <div className="form-error" role="alert">{error}</div>}
          <button type="submit" className="auth-submit" disabled={submitting || sending || (isRegister && !passwordValid) || (needsPhone && (!challenge || code.length !== 6 || !passwordPolicy.phoneAvailable))}>{submitting ? t("auth.working") : isRegister ? t("auth.createAccount") : t("auth.signIn")} {languagePackDirection(languagePackId) === "ltr" ? <ArrowRight size={17} aria-hidden="true" /> : <ArrowLeft size={17} aria-hidden="true" />}</button>
        </form>
        <p className="auth-switch">{isRegister ? t("auth.haveAccount") : t("auth.noAccount")} <Link href={isRegister ? "/login" : "/register"}>{isRegister ? t("auth.signIn") : t("auth.createAccount")}</Link></p>
      </div>
    </div>
  );
}
