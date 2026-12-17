import { useMemo, useState } from "react";
import { ChevronDown, Globe2 } from "lucide-react";
import { getCountries, getCountryCallingCode, getExampleNumber, isSupportedCountry, type CountryCode } from "libphonenumber-js/min";
import examples from "libphonenumber-js/examples.mobile.json";
import { languagePackTag } from "@/lib/languagePackRegistry";
import { phoneRegistrationCopy } from "./phoneRegistrationCopy";
import { registrationNumber, type PhoneEntry } from "./registrationNumber";
import styles from "./PhoneRegistration.module.css";

function mobileHint(country: CountryCode) {
  const sample = getExampleNumber(country, examples);
  if (!sample) return "";
  const number = sample.formatInternational().slice(sample.countryCallingCode.length + 1).trim();
  return number.replace(/\d/g, (digit, index) => index === 0 ? digit : "X");
}

export default function RegistrationPhone({ initialCountry, language, disabled, onChange }: Readonly<{
  initialCountry?: CountryCode; language: string; disabled: boolean; onChange: (number: string) => void;
}>) {
  const copy = phoneRegistrationCopy(language);
  const [entry, setEntry] = useState<PhoneEntry>({ country: initialCountry, text: "", international: "" });
  const [touched, setTouched] = useState(false);
  const { country, text, international } = entry;
  const invalid = touched && Boolean(text.trim()) && !international;
  const choices = useMemo(() => {
    const tag = languagePackTag(language);
    const names = new Intl.DisplayNames([tag, "en"], { type: "region" });
    const collator = new Intl.Collator(tag);
    return getCountries().map(id => ({
      id, name: names.of(id) ?? id, prefix: "+" + getCountryCallingCode(id),
    })).sort((a, b) => collator.compare(a.name, b.name));
  }, [language]);

  function update(value: string, selected?: CountryCode) {
    const next = registrationNumber(value, selected);
    setEntry(next);
    setTouched(false);
    onChange(next.international);
  }

  return <div className={styles.mobile}>
    <label htmlFor="signup-phone"><span>{copy.phone}</span></label>
    <div className={`input-shell ${styles.shell}`} dir="ltr">
      <div className={styles.prefix}>
        <span aria-hidden="true">
          {country ? <><small>{country}</small> +{getCountryCallingCode(country)}</> : <Globe2 size={17} />}
          <ChevronDown size={14} />
        </span>
        <select aria-label={copy.country} value={country ?? ""} disabled={disabled}
          onChange={event => {
            const id = event.target.value;
            if (!isSupportedCountry(id)) return update(text);
            // A partial international entry must not lock the country picker.
            const prefix = getCountryCallingCode(id);
            const local = text.replace(new RegExp(`^\\s*(?:\\+|00)(?:${prefix})?\\s*`), "");
            update(local, id);
          }}>
          <option value="">{copy.country}</option>
          {choices.map(({ id, name, prefix }) => <option key={id} value={id}>{name} ({`\u2066${prefix}\u2069`})</option>)}
        </select>
      </div>
      <input id="signup-phone" type="tel" autoComplete="tel" placeholder={country ? mobileHint(country) : `+ ${copy.country}`} dir="ltr"
        required maxLength={40} value={text} disabled={disabled} aria-invalid={invalid}
        aria-describedby={invalid ? "phone-error phone-hint" : "phone-hint"}
        onChange={event => update(event.target.value, country)} onBlur={() => setTouched(true)} />
    </div>
    {invalid && <p id="phone-error" role="alert" className={styles.invalid}>{copy.invalid}</p>}
  </div>;
}
