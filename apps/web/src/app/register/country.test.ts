import { describe, expect, it } from "vitest";
import { signupCountry } from "./country";

describe("registration country suggestion", () => {
  it.each([
    ["ae", "AE"], ["IQ", "IQ"], ["DE", "DE"],
  ])("prefers the visitor country from the edge (%s)", async (value, country) => {
    expect(await signupCountry(new Headers({ "cf-ipcountry": value, "x-real-ip": "8.8.8.8" }))).toBe(country);
  });

  it.each([
    ["37.236.0.1", "IQ"], ["::ffff:37.236.0.1", "IQ"], ["86.96.0.1", "AE"], ["2001:8f8::1", "AE"],
  ])("reads the bundled IP data for %s", async (ip, country) => {
    expect(await signupCountry(new Headers({ "x-real-ip": ip }))).toBe(country);
  });

  it("uses the connecting IP behind a CDN and never guesses from its edge", async () => {
    const headers = new Headers({ "cf-ray": "request", "cf-ipcountry": "XX", "x-real-ip": "8.8.8.8" });
    expect(await signupCountry(headers)).toBeUndefined();
    headers.set("cf-connecting-ip", "86.96.0.1");
    expect(await signupCountry(headers)).toBe("AE");
  });

  it.each(["", "::1", "192.168.10.1", "172.20.4.3", "127.0.0.1", "10.1.2.3", "2001:db8::1",
    "192.0.2.1", "203.0.113.1", "fe80::1%eth0", "86.96.0.1, 37.236.0.1", "unknown"])(
    "leaves country selection manual for %s", async ip => {
      expect(await signupCountry(new Headers({ "cf-ipcountry": "ZZ", "x-real-ip": ip,
        "x-forwarded-for": "37.236.0.1", "accept-language": "ar-IQ" }))).toBeUndefined();
    });
});
