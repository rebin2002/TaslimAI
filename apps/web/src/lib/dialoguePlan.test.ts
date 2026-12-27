import { describe, expect, it } from "vitest";
import { editLine, extractDialogue, mentionsSpeech, requiredSeconds, schedule, suggestLines } from "./dialoguePlan";

const catalog = {
  voices: [{id:"eleven:Talia"},{id:"eleven:Warren"}], languages:["en","ckb","ar"],
  dialects:{ckb:["Sorani","Erbil Sorani"],ar:["Iraqi"]},
};

describe("Movie Studio script breakdown",()=>{
  it("separates Sorani dialogue from action and reuses the recurring voice",()=>{
    const prompt="A young Kurdish woman receives a phone call and says “بەڕاستی؟ گاڵتە دەکەیت یان بە جدیتە؟” The man outside her house replies “دەرگاکە بکەرەوە، خۆت دەیبینیت.” She asks “تۆیت؟”";
    const lines=suggestLines(extractDialogue(prompt),15,"en",prompt,catalog);
    expect(lines.map(l=>l.text)).toEqual(["بەڕاستی؟ گاڵتە دەکەیت یان بە جدیتە؟","دەرگاکە بکەرەوە، خۆت دەیبینیت.","تۆیت؟"]);
    expect(lines.map(l=>l.name)).toEqual(["Woman","Man","Woman"]);
    expect(lines.map(l=>l.voice)).toEqual(["eleven:Talia","eleven:Warren","eleven:Talia"]);
    expect(lines.every(l=>l.language==="ckb" && l.dialect==="Sorani")).toBe(true);
    expect(lines[0].endMilliseconds).toBe(lines[1].startMilliseconds);
    expect(lines[2].endMilliseconds).toBe(15000);
    expect(editLine(lines,0,{voice:"eleven:Maisie"})[2].voice).toBe("eleven:Maisie");
  });
  it("preserves dialogue with speaker names in Iraqi Arabic and ignores shot labels and signs",()=>{
    const prompt='Camera: static\nA sign reads "Open"\nسارة: شلونك؟\nعلي: زين، إنت شلونچ؟';
    const lines=suggestLines(extractDialogue(prompt),6,"ar",prompt,catalog);
    expect(lines.map(l=>l.name)).toEqual(["سارة","علي"]);
    expect(lines.every(l=>l.dialect==="Iraqi")).toBe(true);
    expect(extractDialogue('Title: "Hello"\nA car crosses a bridge.')).toEqual([]);
    expect(mentionsSpeech("They have a conversation")).toBe(true);
  });
  it("keeps a multi-paragraph monologue intact and separates the next cue",()=>{
    const monologue="دایە، ئەمڕۆ هەواڵێکی زۆر خۆشم بیست.\n\nدایە... منیش دەبمە دایک.";
    expect(extractDialogue('Sara:\n“'+monologue+'”\nAram:\nHello.')).toEqual([
      {speaker:"Sara",text:monologue},{speaker:"Aram",text:"Hello."}
    ]);
    expect(extractDialogue('Mara: "Ready?" Aram: "Yes."')).toEqual([
      {speaker:"Mara",text:"Ready?"},{speaker:"Aram",text:"Yes."}
    ]);
    expect(extractDialogue("Camera:\nA wide shot of Erbil.")).toEqual([]);
  });
  it("keeps a long script intact beyond the Quick duration",()=>{
    const text="one two three four five ".repeat(20).trim();
    const lines=suggestLines(extractDialogue("Mara: "+text),5,"en","",catalog);
    expect(requiredSeconds(lines)).toBeGreaterThan(30);
    expect(schedule(lines,30)[0].text).toBe(text);
  });
  it("accepts unquoted lines, different quotes and Chinese punctuation",()=>{
    expect(extractDialogue("Mara says hello there.")[0]).toMatchObject({speaker:"Mara",text:"hello there."});
    expect(extractDialogue("John: «Hi!»\n明：你好。").map(l=>l.text)).toEqual(["Hi!","你好。"]);
  });
});
