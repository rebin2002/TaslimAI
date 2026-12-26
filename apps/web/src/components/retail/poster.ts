import type { CopyLanguage } from "./copy";
export interface Poster {
  product: string;
  headline: string;
  offer: string;
  dealer: string;
  cta: string;
  language: CopyLanguage;
  ratio: string;
  color: string;
}
export const palettes = [
  ["#0b292a", "#9de4c6"],
  ["#302344", "#ffd1be"],
  ["#1a273d", "#ffcf7e"],
] as const;
export function saveFile(content: Blob, name: string) {
  const url = URL.createObjectURL(content);
  const link = document.createElement("a");
  link.href = url;
  link.download = name;
  document.body.appendChild(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1500);
}
export function paint(
  canvas: HTMLCanvasElement,
  p: Poster,
  photo: HTMLImageElement,
  logo?: HTMLImageElement,
) {
  const context = canvas.getContext("2d");
  if (!context) throw new Error("Canvas unavailable");
  const ctx = context;
  const tall = p.ratio === "9:16";
  const square = p.ratio === "1:1";
  const w = (canvas.width = square || tall ? 1080 : 1920),
    h = (canvas.height = tall ? 1920 : 1080);
  const [bg, accent] =
    palettes.find((row) => row[0] === p.color) ?? palettes[0];
  ctx.fillStyle = bg;
  ctx.fillRect(0, 0, w, h);
  const rtl = p.language === "ku" || p.language === "ar";
  const left = tall ? 60 : square ? (rtl ? 544 : 36) : rtl ? 940 : 80,
    tw = tall ? 960 : square ? 500 : 900;
  const x = tall ? 52 : square ? (rtl ? 36 : 580) : rtl ? 60 : 1040,
    y = tall ? 52 : square ? 116 : 60,
    pw = tall ? 976 : square ? 464 : 820,
    ph = tall ? 854 : square ? 848 : 960;
  ctx.fillStyle = "#faf9f4";
  ctx.beginPath();
  ctx.roundRect(x, y, pw, ph, 42);
  ctx.fill();
  const image = (
    file: HTMLImageElement,
    a: number,
    b: number,
    width: number,
    height: number,
  ) => {
    const scale = Math.min(
      width / file.naturalWidth,
      height / file.naturalHeight,
    );
    const iw = file.naturalWidth * scale,
      ih = file.naturalHeight * scale;
    ctx.drawImage(file, a + (width - iw) / 2, b + (height - ih) / 2, iw, ih);
  };
  image(photo, x + 18, y + 18, pw - 36, ph - 36);
  const start = tall ? 965 : 92;
  if (logo) {
    ctx.fillStyle = "#fff";
    ctx.beginPath();
    ctx.roundRect(left + (rtl ? tw - 220 : 0), start, 220, 102, 14);
    ctx.fill();
    image(logo, left + (rtl ? tw - 220 : 0) + 9, start + 8, 202, 86);
  }
  // Measure complete phrases in the canvas shaping engine, including RTL runs.
  // Never crop the product or silently drop the end of a price or headline.
  function line(
    value: string,
    top: number,
    font: number,
    rows: number,
    color: string,
  ) {
    const text = value.trim().replace(/\s+/g, " ");
    if (!text) return;
    ctx.direction = rtl ? "rtl" : "ltr";
    ctx.textAlign = rtl ? "right" : "left";
    ctx.fillStyle = color;
    ctx.textBaseline = "middle";
    for (
      let size = square ? Math.min(font, 52) : font;
      size >= (square ? 22 : 26);
      size -= 2
    ) {
      ctx.font = "700 " + size + "px Arial, sans-serif";
      const lines: string[] = [];
      let part = "";
      for (const token of text.split(" ")) {
        const next = part ? part + " " + token : token;
        if (part && ctx.measureText(next).width > tw) {
          lines.push(part);
          part = token;
        } else part = next;
      }
      lines.push(part);
      if (
        lines.length > rows ||
        lines.some((l) => ctx.measureText(l).width > tw)
      )
        continue;
      lines.forEach((l, i) =>
        ctx.fillText(l, left + (rtl ? tw : 0), top + i * size * 1.28),
      );
      return;
    }
    throw new RangeError("Copy exceeds poster space");
  }
  line(p.product, start + 170, 48, 1, accent);
  line(p.headline, start + 298, 72, 3, "#ffffff");
  line(p.offer, start + 600, 68, 1, accent);
  line(p.cta, start + 720, 46, 2, "#ffffff");
  line(p.dealer, start + 870, 40, 1, accent);
}
