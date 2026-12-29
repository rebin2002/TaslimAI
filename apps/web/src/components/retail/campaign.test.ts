import { describe, it, expect } from "vitest";
import { campaignRatio, findAds, choices } from "./campaign";
import { remainingMargin } from "./margin";
import { retailLanguage } from "./copy";
import { isPublicDocPath } from "@/middleware";

describe("Retail release", () => {
  it("keeps the anonymous showcase separate from private routes and payloads", () => {
    expect(isPublicDocPath("/discover")).toBe(true);
    for (const name of [
      "/",
      "/discover.rsc",
      "/discover/other",
      "/Discover",
      "/create/product-ad",
      "/account/admin/finance",
    ])
      expect(isPublicDocPath(name)).toBe(false);
  });
  it("includes all approved template IDs and four draft languages", () => {
    const all = findAds("en", "", "", "", "");
    expect(new Set(all.map((x) => x.id)).size).toBe(124);
    expect(new Set(all.map((x) => x.title)).size).toBe(124);
    expect(new Set(all.map((x) => x.group)).size).toBe(8);
    const local = all.filter((r) => r.id.startsWith("IQ-"));
    expect(all.filter((r) => r.id.startsWith("ADS-"))).toHaveLength(100);
    expect(local.filter((r) => r.seconds)).toHaveLength(20);
    expect(findAds("ku", "IQ-", "", "1:1", "0")).toHaveLength(4);
    for (const r of all) {
      expect(["9:16", "16:9", "1:1"]).toContain(r.ratio);
      expect([0, 5, 10, 15, 20, 30]).toContain(r.seconds);
      for (const lang of ["ar", "en", "ku", "zh"] as const) {
        expect(r.hook[lang].trim()).not.toBe("");
        expect(r.cta[lang].trim()).not.toBe("");
      }
    }
    expect(retailLanguage("zh-CN")).toBe("zh");
    expect(findAds("ku", "ADS-001", "GP", "9:16", "10")).toHaveLength(1);
    expect(findAds("ar", "", "", "16:9", "30")).toHaveLength(15);
  });
  it("keeps the original Quick Draft format during handoff", () => {
    expect(campaignRatio("square")).toBe("1:1");
    expect(campaignRatio("story")).toBe("9:16");
    expect(campaignRatio("landscape")).toBe("16:9");
    expect(campaignRatio()).toBe("9:16");
  });
  it("does not split or invent a substitute price for unavailable shots", () => {
    const option = {
      resolution: "720p",
      quality: "Standard",
      maximum: 15,
      amounts: { "10": 1.5, "15": 2, "30": 3 },
    };
    const menu = { managed: true, options: [option] };
    expect(choices(menu, 10, "9:16")).toEqual([option]);
    expect(choices(menu, 10, "1:1")).toEqual([]);
    expect(choices(menu, 30, "16:9")).toEqual([]);
    expect(choices(menu, 5, "16:9")).toEqual([]);
    expect(choices(null, 10, "16:9")).toEqual([]);
  });
  it("separates provider costs, full use and referral cost", () => {
    expect(remainingMargin(59, 150000, 0.25, 2.9, 0.3, 0)?.margin).toBeCloseTo(
      33.03,
    );
    expect(remainingMargin(59, 80000, 0.25, 2.9, 0.3, 5)?.after).toBeCloseTo(
      57.69,
    );
    expect(remainingMargin(29, 40000, 0.25, 2.9, 0.3, 0)?.headroom).toBeCloseTo(
      1.58,
    );
    expect(remainingMargin(0, 100, 0.25, 2, 0.3, 0)).toBeNull();
  });
});
