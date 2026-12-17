import { readFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { BlockList, isIP } from "node:net";
import { join } from "node:path";
import { isSupportedCountry, type CountryCode } from "libphonenumber-js/min";
import { Reader } from "mmdb-lib";

// A display hint only. Never use these headers for identity, OTP limits or access.
const excluded = new BlockList();
for (const [network, bits] of [
  ["0.0.0.0", 8], ["10.0.0.0", 8], ["100.64.0.0", 10], ["127.0.0.0", 8],
  ["169.254.0.0", 16], ["172.16.0.0", 12], ["192.0.0.0", 24], ["192.0.2.0", 24],
  ["192.168.0.0", 16], ["198.18.0.0", 15], ["198.51.100.0", 24], ["203.0.113.0", 24],
  ["224.0.0.0", 3],
] as const) excluded.addSubnet(network, bits);
excluded.addSubnet("2001:db8::", 32, "ipv6");

function supported(value: unknown): CountryCode | undefined {
  const code = typeof value === "string" ? value.trim().toUpperCase() : "";
  return /^[A-Z]{2}$/.test(code) && isSupportedCountry(code) ? code : undefined;
}

// Load the pinned IPv4/IPv6 data once per server process. Do not retain IPs or
// serialize request metadata into the registration page.
async function openCountries() {
  const resolve = createRequire(join(process.cwd(), "package.json")).resolve;
  const file = resolve("@ip-location-db/geo-whois-asn-country-mmdb/geo-whois-asn-country.mmdb");
  return new Reader(await readFile(file));
}
let countries: ReturnType<typeof openCountries> | undefined;

export async function signupCountry(headers: Pick<Headers, "get">): Promise<CountryCode | undefined> {
  const country = supported(headers.get("cf-ipcountry"));
  if (country) return country;
  // For proxied requests the Railway peer can be a CDN server.
  const source = headers.get("cf-ray") ? "cf-connecting-ip" : "x-real-ip";
  const ip = headers.get(source)?.trim().replace(/^::ffff:(?=\d+\.)/i, "");
  if (!ip || ip.length > 45 || ip.includes("%")) return undefined;
  const version = isIP(ip);
  if (!version || (version === 6 && !/^[23][\da-f]{3}:/i.test(ip))) return undefined;
  if (excluded.check(ip, version === 6 ? "ipv6" : "ipv4")) return undefined;
  try {
    countries ??= openCountries();
    const row: unknown = (await countries).get(ip);
    return row && typeof row === "object" && "country_code" in row ? supported(row.country_code) : undefined;
  } catch {
    // Registration stays available even if country data is unavailable.
    return undefined;
  }
}
