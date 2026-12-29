import { request, type GenerationJob } from "./api";

export const resolutions = ["480p","720p","1080p","2160p"] as const;
export const levels = ["Fast","Standard","Cinematic"] as const;
export const names = { Fast: "Preview", Standard: "Standard", Cinematic: "Pro" };
export type QuickSpeaker = {
  name:string; voice:string; language:string; dialect:string; text:string;
  startMilliseconds:number; endMilliseconds:number;
};
export type Output = { actionEffects?:boolean; independentSound?:boolean; ambience?: "rain"|"wind"|"room"|"street"|null; voiceover?:boolean; resolution: typeof resolutions[number]; quality: typeof levels[number]; audio: boolean };
export type Menu = { sceneBased?:boolean; managed: boolean; options: {resolution: string; quality: string; maximum: number; amounts: Record<string,number>}[] };
export const defaults: Output = {resolution:"720p",quality:"Standard",audio:false};
// An untouched project in a workspace without tier routing keeps its existing
// finish-level workflow. Persist any explicit choice, even if later unavailable.
export function briefOutput(mode:"Full"|"Quick",menu:Menu|null,output:Output,explicit:boolean) {
  return mode==="Full" && !menu?.managed && !explicit ? undefined : output;
}

export const base = "/api/movie-studio/output";
export type Advice = { dialogue?: import("./dialoguePlan").Excerpt[]; seconds: number; reason: string; rewrite?: string | null };
export type Timing = { workspaceId:string; prompt:string; seconds:number; scope:"Quick"|"Full"|"Shot"; context?:string; language:string };
export type Quote = { maximumUsd:number; fingerprint:string; scene?:string; sync?:boolean };

export function eligible(menu: Menu | null, output: Partial<Output>, seconds?: number, ratio = "16:9") {
  if (ratio !== "16:9" && ratio !== "9:16") return [];
  return menu?.options.filter(o => (!output.resolution || o.resolution === output.resolution)
    && (!output.quality || o.quality === output.quality)
    && (seconds === undefined || (Number.isInteger(seconds) && seconds >= 4 && seconds <= o.maximum
      && (!menu.managed || o.amounts[seconds] > 0)))) ?? [];
}
export const usd = (amount: number) => amount.toLocaleString("en-US",{ style:"currency", currency:"USD", maximumFractionDigits:8 });
export function price(menu: Menu | null, output: Output, seconds:number, ratio: string) {
  const value=eligible(menu,output,seconds,ratio)[0]?.amounts[seconds];
  return value ? usd(value) : null;
}
export const reviewQuick = (id: string, quote?: Quote, confirmNoSpeech?: boolean) => request<Quote | { job:GenerationJob }>(
  base+"/"+encodeURIComponent(id)+"/quick",{method:"POST",body:JSON.stringify({ ...quote, confirm:!!quote, confirmNoSpeech })},true,false,false);
export const timing = (input:Timing) => request<Advice>(base+"/director-check",
  { method:"POST",body:JSON.stringify(input) },true,true,false);

export const shortenDialogue = (workspaceId: string, seconds: number, lines: string[]) =>
  request<string[]>(base+"/shorten",{method:"POST",body:JSON.stringify({workspaceId,seconds,lines})},true,true,false);
