import { describe, expect, it } from "vitest";
import { registrationNumber } from "./registrationNumber";

describe("signup dialing codes", () => {
  it.each([
    ["0750 123 4567", "IQ", "+9647501234567"],
    ["٧٥٠١٢٣٤٥٦٧", "IQ", "+9647501234567"],
    ["050 123 4567", "AE", "+971501234567"],
    ["۵۰۱۲۳۴۵۶۷", "AE", "+971501234567"],
    ["971501234567", "AE", "+971501234567"],
    ["06 6982", "IT", "+39066982"],
  ] as const)("formats %s within the chosen country", (text, country, international) => {
    expect(registrationNumber(text, country)).toMatchObject({ country, international });
  });
  it("lets a pasted number replace the suggestion without stacking prefixes", () => {
    expect(registrationNumber("+٩٧١ ٥٠ ١٢٣ ٤٥٦٧", "IQ")).toEqual({
      country: "AE", text: "501234567", international: "+971501234567",
    });
    expect(registrationNumber("009647501234567", "AE")).toEqual({
      country: "IQ", text: "7501234567", international: "+9647501234567",
    });
    expect(registrationNumber("011971501234567", "US")).toEqual({
      country: "AE", text: "501234567", international: "+971501234567",
    });
  });
  it("allows explicit international entry even when no IP hint exists", () => {
    expect(registrationNumber("+12025550142").international).toBe("+12025550142");
    expect(registrationNumber("07501234567").international).toBe("");
  });
  it.each(["", "+", "123", "not a phone", "0501234567 ext 7", "+971+971501234567"])(
    "withholds incomplete or ambiguous input %s", text => {
      expect(registrationNumber(text, "AE").international).toBe("");
    });
});
