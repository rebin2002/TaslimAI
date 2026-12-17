import { getCountryCallingCode, parsePhoneNumberFromString, type CountryCode } from "libphonenumber-js/min";
import { asciiDigits } from "./phoneRegistrationCopy";

export type PhoneEntry = { country?: CountryCode; text: string; international: string };

export function registrationNumber(input: string, country?: CountryCode): PhoneEntry {
  const text = asciiDigits(input).replace(/[\u200e\u200f\u061c]/g, "");
  const raw = text.trim().replace(/^00/, "+");
  const explicit = raw.startsWith("+");
  const incomplete = { country: explicit ? undefined : country, text, international: "" };
  if ((!country && !explicit) || !/^\+?[0-9 ()-]+$/.test(raw) || text.length > 40) return incomplete;

  // National prefixes are country-specific. Let the numbering plan handle
  // optional trunk zeros and significant zeros rather than trimming blindly.
  const parsed = parsePhoneNumberFromString(raw, { defaultCountry: country, extract: false });
  if (!parsed?.isPossible()) return incomplete;
  // Some countries also support other international access prefixes (e.g. 011).
  if (explicit || !country || getCountryCallingCode(country) !== parsed.countryCallingCode) {
    if (!parsed.country) return { country: undefined, text, international: parsed.number };
    return { country: parsed.country, text: parsed.nationalNumber, international: parsed.number };
  }
  return { country, text, international: parsed.number };
}
