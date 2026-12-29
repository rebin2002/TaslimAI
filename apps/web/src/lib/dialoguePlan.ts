import type { QuickSpeaker } from "./movieOutput";

export type Excerpt = { speaker: string | null; text: string; language?: string | null; dialect?: string | null };
// An already-open project can still hold a pre-alias cast key during a rolling deployment.
export const isScriptedVoice = (id: string) => id.startsWith("cast:") || id.startsWith("eleven:");
export type VoiceMenu = { languages: string[]; dialects?: Record<string,string[]>; voices: { id: string; gender?: string | null }[] };

const spoken = /(?:\b(?:say[s]?|said|asks?|repl(?:y|ies)|whispers?|shouts?|narrates?|voice[ -]?over|dialogue|speaker|narrator)\b|دەڵێت?|وەڵام دەدات|دەپرسی|يقول|تقول|تگول|يگول|قالت?|يرد|ترد|旁白|说道|说)/iu;
const quotes = /“([^”]+)”|«([^»]+)»|「([^」]+)」|"([^"]+)"|‘([^’]+)’|(?:^|[\s:])'([^'\n]+)'(?=$|[.,!?\s])/gu;
const caption = /(?:\b(?:logo|title|caption|sign|text|label|subtitle|reads?|spelled|written|displays?)\b|لافتة|عنوان|نووسراو|字幕|标题)[\s:：,]*$/iu;
const visual = /^(?:camera|shot|scene|action|style|time|setting|location|lighting|background|music|sound|duration|audio|visuals?|mood|notes?|title|prompt|language|dialect|description|text|negative prompt|camera movement|المشهد|الكاميرا|النص|مدة|دیمەن|کامێرا|镜头|场景|画面)$/iu;
const actorLine = /^([\p{L}\p{M}][\p{L}\p{M}\p{N} ._’'-]{0,48})\s*[:：]\s*(.+)$/u;
const female = /(?:\b(?:woman|girl|wife|mother|daughter|sister|she|female|lady|her)\b|کچە?|ژن|دایک|الأم|امرأة|البنت|المرأة|فتاة|女|她)/iu;
const male = /(?:\b(?:man|boy|husband|father|son|brother|he|male|his)\b|پیاو|کوڕ|باوک|الأب|الرجل|رجل|الولد|男|他)/iu;

// Do not rewrite the dialogue. Labels and direction text are only speaker hints.
function speakerName(prefix: string, previous: Excerpt[], index: number): string {
  const context = prefix.trim().split(/[.!?؟。]\s*/u).pop()!.trim();
  const tag = context.match(/(?:^|[,،;؛]\s*)([^:：,،;؛]{1,48})\s*[:：]\s*$/u)?.[1];
  if (tag && !spoken.test(tag)) return tag.trim();
  const hint = context.split(spoken)[0].trim().replace(/[,،:：]\s*$/u,"");
  const role = [...hint.matchAll(/\b(woman|man|mother|father|girl|boy|wife|husband|sister|brother|narrator|she|he)\b/giu)].at(-1)?.[0];
  if (role) {
    const lower = role.toLowerCase();
    if (lower === "she" || lower === "he") {
      const previousRole = previous.slice().reverse().find(l => (lower==="she"?female:male).test(l.speaker??""));
      return previousRole?.speaker || (lower==="she"?"Woman":"Man");
    }
    return lower[0].toUpperCase()+lower.slice(1);
  }
  if (/narrator|voice[ -]?over|narrates?|旁白/i.test(context)) return "Narrator";
  const named = /(?:^|\s)(\p{Lu}[\p{L}’'-]{1,38})$/u.exec(hint);
  if (named) return named[1];
  if (hint && hint.length <= 32 && spoken.test(context)) return hint;
  return "Speaker "+(index+1);
}

// A line break inside a quotation belongs to the speaker. A break after a name
// introduces their next line. Preserve the original punctuation and paragraph breaks.
function scriptRows(source:string) {
  const rows:string[]=[];
  let start=0;
  let cursor=0;
  const consumeUntil=(end:number)=>{
    for(;cursor<end;cursor++) if(source[cursor]==="\n") {
      rows.push(source.slice(start,cursor).trim());
      start=cursor+1;
    }
  };
  for(const match of source.matchAll(quotes)){
    consumeUntil(match.index!);
    cursor=match.index!+match[0].length;
  }
  consumeUntil(source.length);
  rows.push(source.slice(start).trim());
  return rows;
}

export function extractDialogue(source: string, script=false): Excerpt[] {
  const lines: Excerpt[] = [];
  let heading="";
  for (const row of scriptRows(source)) {
    let value = row.replace(/^[-–—•]\s*/u,"");
    if (!value) continue;
    const header = /^([\p{L}\p{M}][\p{L}\p{M}\p{N} ._’'-]{0,48})\s*[:：]$/u.exec(value);
    if (header) {
      heading=visual.test(header[1].trim())?"":value;
      continue;
    }
    if(heading && !actorLine.test(value))value=heading+" "+value;
    heading="";
    const labelled = actorLine.exec(value);
    if (labelled && visual.test(labelled[1].trim()) && !spoken.test(labelled[2])) continue;
    const matches = Array.from(value.matchAll(quotes));
    let offset = 0;
    for (const match of matches) {
      const prefix = value.slice(offset,match.index);
      offset = match.index! + match[0].length;
      const text = match.slice(1).find(Boolean)?.trim();
      if (!text || caption.test(prefix.trim())) continue;
      lines.push({speaker:speakerName(prefix,lines,lines.length),text});
    }
    if (matches.length) continue;
    const verb = spoken.exec(value);
    const after = verb && value.slice(verb.index+verb[0].length).replace(/^[\s:：,،-]+/u,"");
    if (labelled && !visual.test(labelled[1].trim())) {
      lines.push({speaker:speakerName(labelled[1]+":",lines,lines.length),text:labelled[2].trim()});
    } else if (verb && after && !/^(?:in |to |that |with |a |the |softly|quietly|loudly)/iu.test(after) && !/^[.!?؟。]$/u.test(after)) {
      lines.push({speaker:speakerName(value.slice(0,verb.index+verb[0].length),lines,lines.length),text:after});
    } else if (script) lines.push({speaker:"",text:value});
  }
  return lines;
}

export function mentionsSpeech(text:string) {
  return spoken.test(text) || /\b(?:speech|speaks?|talks?|dialog|conversation|narration|speaking)\b|حوار|يتكلم|قسە دەک|دیالۆگ|对话/iu.test(text);
}

export function estimateMs(text: string) {
  const value = text.trim();
  if (!value) return 0;
  const han = value.match(/[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}]/gu)?.length ?? 0;
  const words = value.replace(/[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}]/gu," ").match(/[\p{L}\p{M}\p{N}’']+/gu) ?? [];
  const beats=words.reduce((n,w)=>n+Math.max(1,w.length/9),0);
  const pauses=value.match(/[,.!?،؛؟…。！？]+(?=.)/gu)?.length ?? 0;
  return Math.ceil(Math.max(850,beats*420 + han*235 + pauses*170 + 240)/50)*50;
}

export function requiredSeconds(lines: QuickSpeaker[]) {
  return Math.ceil(lines.reduce((total,line)=>total+estimateMs(line.text),0)/1000);
}

export function schedule(lines: QuickSpeaker[], seconds: number) {
  const weights=lines.map(l=>estimateMs(l.text)||1000);
  const total=weights.reduce((sum,n)=>sum+n,0);
  const duration=Math.max(0,Math.round(seconds*1000));
  let cursor=0;
  return lines.map((line,i)=>{
    const startMilliseconds=Math.round(duration*cursor/total);
    cursor+=weights[i];
    return {...line,startMilliseconds,endMilliseconds:Math.round(duration*cursor/total)};
  });
}

function speechProfile(excerpt:Excerpt, fallback:string, context:string, catalog?:VoiceMenu) {
  const text=excerpt.text;
  const lang=fallback.toLowerCase().split("-")[0];
  const base=({ku:"ckb",kurdish:"ckb",arabic:"ar",english:"en",chinese:"zh"} as Record<string,string>)[lang]??lang;
  const arabic=/\p{Script=Arabic}/u.test(text);
  const kurdish=/[ەڕێڵۆڤژ]/u.test(text) || (arabic && /sorani|kurdish|سۆرانی/iu.test(context) && !/[أإة]/u.test(text));
  const language=excerpt.language && catalog?.languages.includes(excerpt.language) ? excerpt.language :
    kurdish?"ckb":arabic && ["ar","ckb","fa","ur"].includes(base)?base:arabic?"ar":/\p{Script=Han}/u.test(text)?"zh":base;
  const suggested=language==="ckb"?(/erbil|هەولێر/iu.test(context)?"Erbil Sorani":"Sorani"):
    language==="ar" && /iraqi|عراقي|عراقية|شلون|هس[ةه]|باچر/iu.test(context)?"Iraqi":"";
  const accents=catalog?.dialects?.[language];
  const dialect=excerpt.dialect && accents?.includes(excerpt.dialect)?excerpt.dialect:
    !accents || accents.includes(suggested)?suggested:"";
  return {language,dialect};
}

export function suggestLines(excerpts:Excerpt[],seconds:number,language:string,context:string,catalog?:VoiceMenu) {
  const actors=new Map<string,Pick<QuickSpeaker,"language"|"dialect"|"voice">>();
  const choices=catalog?.voices.filter(v=>isScriptedVoice(v.id))??[];
  const voices=choices.map(v=>v.id);
  const lines=excerpts.map((item,i)=>{
    const name=item.speaker?.trim() || "Speaker "+(i+1);
    const key=name.toLowerCase();
    let profile=actors.get(key);
    if (!profile) {
      const used=new Set(Array.from(actors.values(),p=>p.voice));
      const gender=female.test(name)?"female":male.test(name)?"male":null;
      const preferred=choices.filter(v=>!gender || v.gender===gender).map(v=>v.id);
      const pool=preferred.length?preferred:voices;
      const voice=pool.find(v=>!used.has(v))??pool[0]??"";
      profile={voice,...speechProfile(item,language,context,catalog)};
      actors.set(key,profile);
    }
    return {name,text:item.text,...profile,startMilliseconds:0,endMilliseconds:0};
  });
  return schedule(lines,seconds);
}

export function editLine(lines:QuickSpeaker[],index:number,patch:Partial<QuickSpeaker>) {
  const changed={...lines[index],...patch};
  const key=changed.name.trim().toLowerCase();
  const same=(l:QuickSpeaker)=>key && l.name.trim().toLowerCase()===key;
  if ("name" in patch) {
    const actor=lines.find((l,i)=>i!==index && same(l));
    if (actor) Object.assign(changed,{language:actor.language,dialect:actor.dialect,voice:actor.voice});
  }
  return lines.map((line,i)=> i===index?changed:same(line)?
    {...line,language:changed.language,dialect:changed.dialect,voice:changed.voice}:line);
}

// Keep an edit alongside the script it was made against. A cast or timing edit must
// never make the draft's old words authoritative for a later version of the prompt.
export type DialogueEdits = { script: Excerpt[]; lines: QuickSpeaker[] };

export function syncDialogue(edits: DialogueEdits | null, script: Excerpt[], suggested: QuickSpeaker[], seconds: number) {
  if (!edits) return suggested;
  const { script: previous, lines } = edits;
  if (script.length === previous.length && script.every((line,i) =>
    line.speaker === previous[i].speaker && line.text === previous[i].text)) {
    return suggested.length && !lines.some(l=>l.name || l.text || l.voice) ? suggested : lines;
  }

  // Match exact lines first so inserting or moving a line cannot shift another
  // character's edits. Then match changed words within the same speaker.
  const key = (name:string) => name.trim().toLowerCase();
  const original = previous.map((item,i)=>({name:item.speaker?.trim() || "Speaker "+(i+1),text:item.text}));
  const unused = new Set(lines.map((_,i)=>i));
  const linked = new Map<number,QuickSpeaker>();
  function match(kind:"exact"|"speaker"|"position") {
    original.forEach((item,i)=>{
      if (linked.has(i)) return;
      for (const j of unused) {
        const line = lines[j];
        if (kind === "position" ? i !== j : key(line.name) !== key(item.name)) continue;
        if (kind === "exact" && item.text !== line.text) continue;
        linked.set(i,line);
        unused.delete(j);
        break;
      }
    });
  }
  match("exact");
  match("speaker");
  if (original.length === lines.length) match("position");

  const profiles = new Map(lines.filter(l=>l.name.trim()).map(line=>[key(line.name),line]));
  const remaining = new Set(original.map((_,i)=>i));
  const updated = suggested.flatMap(line=>{
    const i = original.findIndex((old,j)=>remaining.has(j) && old.text === line.text && key(old.name) === key(line.name));
    if (i >= 0) {
      remaining.delete(i);
      const existing = linked.get(i);
      // Preserve an explicit edit or removal only while its source line is unchanged.
      return existing ? [existing] : [];
    }
    const actor = profiles.get(key(line.name));
    return [actor ? {...line, voice:actor.voice || line.voice, language:actor.language, dialect:actor.dialect} : line];
  });
  for (const i of unused) {
    const extra=lines[i];
    if (extra.name || extra.text) updated.push(extra);
  }
  return scheduleWithMarks(lines, updated, seconds);
}

export function scheduleWithMarks(lines: QuickSpeaker[], updated: QuickSpeaker[], seconds: number) {
  // An untouched, manually timed line is a fixed interval. Distribute only
  // the words between these intervals. Leave time conflicts visible for
  // review instead of moving a user's marks to make the script fit.
  const baseline = schedule(lines, seconds);
  const fixed = new Set(lines.filter((line,i) =>
    // A 0–0 pair is an unscheduled placeholder, not a user-selected interval.
    (line.startMilliseconds !== 0 || line.endMilliseconds !== 0) &&
    Number.isFinite(line.startMilliseconds) && Number.isFinite(line.endMilliseconds) &&
    (line.startMilliseconds !== baseline[i].startMilliseconds ||
     line.endMilliseconds !== baseline[i].endMilliseconds)));
  if (!updated.some(line => fixed.has(line))) return schedule(updated, seconds);

  const result: QuickSpeaker[] = [];
  let from = 0;
  let start = 0;
  for (let i = 0; i <= updated.length; i++) {
    const anchor = updated[i];
    if (anchor && !fixed.has(anchor)) continue;
    const end = anchor ? anchor.startMilliseconds : seconds * 1000;
    const span = Math.max(0, end - start);
    for (const line of schedule(updated.slice(from, i), span / 1000)) {
      result.push({...line, startMilliseconds:start + line.startMilliseconds,
        endMilliseconds:start + line.endMilliseconds});
    }
    if (anchor) {
      result.push(anchor);
      start = anchor.endMilliseconds;
      from = i + 1;
    }
  }
  return result;
}
