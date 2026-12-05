import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

const wizardStyles = readFileSync(new URL("./ProductAdInputWizard.module.css", import.meta.url), "utf8");

// WCAG 1.4.3 AA minimum for normal (non-large) text.
const MINIMUM_TEXT_CONTRAST = 4.5;

const theme = readFileSync(new URL("../app/design-system.css", import.meta.url), "utf8");
const screenTokens = theme.match(/:root\s*\{([^}]+)\}/)?.[1];
if (!screenTokens) throw new Error("Missing screen palette");
const palette = new Map(Array.from(screenTokens.matchAll(/(--ui-[\w-]+):\s*([^;]+);/g), match => [match[1], match[2].trim()]));

function paletteValue(token: string): string {
  const value = palette.get(token);
  if (!value) throw new Error(`Missing design token: ${token}`);
  return value;
}

function surfaceColors(token: string): string[] {
  const value = paletteValue(token);
  // Check the lightest end of the hero as well as each stop used in the gradient.
  const colors = value.match(/#[\da-f]{6}\b/ig);
  if (!colors) throw new Error(`Unsupported surface color: ${value}`);
  return colors;
}

function ruleBody(selector: string): string {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
  const rule = wizardStyles.match(new RegExp(`(?:^|})\\s*${escaped}\\s*\\{([^}]*)\\}`));
  if (!rule) throw new Error(`missing style rule: ${selector}`);
  return rule[1];
}

function declaredTextColor(selector: string): string {
  const value = ruleBody(selector).match(/(?<![\w-])color:\s*([^;]+);/)?.[1]?.trim().toLowerCase();
  if (!value) throw new Error(`no color declared in: ${selector}`);
  const token = value.match(/^var\((--ui-[\w-]+)\)$/)?.[1];
  const color = token ? paletteValue(token) : value;
  if (!/^#[\da-f]{6}$/i.test(color)) throw new Error(`Unsupported text color: ${color}`);
  return color;
}

function contrastRatio(foreground: string, background: string): number {
  const channel = (pair: string) => {
    const value = parseInt(pair, 16) / 255;
    return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  };
  const luminance = (color: string) => {
    const [red, green, blue] = [1, 3, 5].map((start) => channel(color.slice(start, start + 2)));
    return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
  };
  const [lighter, darker] = [luminance(foreground), luminance(background)].sort((first, second) => second - first);
  return (lighter + 0.05) / (darker + 0.05);
}

// Every text rule paired with the most conservative surface it paints on.
const textOnSurface: ReadonlyArray<Readonly<{ label: string; selector: string; surface: string }>> = [
  { label: "shell body text", selector: ".shell", surface: "--ui-canvas" },
  { label: "section eyebrow", selector: ".eyebrow", surface: "--ui-hero" },
  { label: "wizard heading", selector: ".header h1", surface: "--ui-hero" },
  { label: "intro paragraph", selector: ".intro", surface: "--ui-hero" },
  { label: "restored draft notice", selector: ".draftNotice", surface: "--ui-hero" },
  { label: "field label", selector: ".labelText", surface: "--ui-panel" },
  { label: "required mark", selector: ".requiredMark", surface: "--ui-panel" },
  { label: "typed input value", selector: '.field input[type="text"], .field textarea, .field select', surface: "--ui-input" },
  { label: "input placeholder", selector: '.field input::placeholder, .field textarea::placeholder', surface: "--ui-input" },
  { label: "help and file name", selector: ".helpText, .fileName", surface: "--ui-panel" },
  { label: "validation error", selector: ".errorText", surface: "--ui-panel" },
  { label: "file input", selector: ".fileInput", surface: "--ui-input" },
  { label: "file chooser button", selector: ".fileInput::file-selector-button", surface: "--ui-selected" },
  { label: "submit button", selector: ".submitButton", surface: "--ui-accent" },
  { label: "preview heading", selector: ".previewHeading h2", surface: "--ui-panel" },
  { label: "preview mark", selector: ".previewMark", surface: "--ui-selected" },
  { label: "empty preview prompt", selector: ".emptyPreview", surface: "--ui-raised" },
  { label: "preview meta chip", selector: ".previewMeta span", surface: "--ui-selected" },
  { label: "preview headline", selector: ".previewCard h3", surface: "--ui-panel" },
  { label: "preview caption", selector: ".previewCard p", surface: "--ui-panel" },
  { label: "preview asset name", selector: ".previewAsset", surface: "--ui-panel" },
  { label: "local-only notice", selector: ".localNotice", surface: "--ui-selected" },
];

describe("ProductAdInputWizard accessibility styles", () => {
  it("keeps every wizard text color at or above the WCAG AA contrast minimum", () => {
    const belowMinimum = textOnSurface
      .map(({ label, selector, surface }) => ({
        label,
        ratio: Math.min(...surfaceColors(surface).map(color => contrastRatio(declaredTextColor(selector), color))),
      }))
      .filter(({ ratio }) => ratio < MINIMUM_TEXT_CONTRAST)
      .map(({ label, ratio }) => `${label} ${ratio.toFixed(2)}:1`);

    expect(belowMinimum, "text colors below the 4.5:1 minimum").toEqual([]);
  });

  it("keeps the placeholder legible on the input surface", () => {
    expect(contrastRatio(declaredTextColor('.field input::placeholder, .field textarea::placeholder'), paletteValue("--ui-input"))).toBeGreaterThanOrEqual(MINIMUM_TEXT_CONTRAST);
  });

  it("retires the muted greys that failed the AA contrast minimum", () => {
    for (const rejected of ["#8998a7", "#6a7a8b", "#748496"]) {
      expect(wizardStyles, `sub-threshold color ${rejected}`).not.toContain(rejected);
    }
  });
});
