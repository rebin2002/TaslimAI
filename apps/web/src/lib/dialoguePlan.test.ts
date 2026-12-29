import { describe, expect, it } from "vitest";
import { editLine, extractDialogue, mentionsSpeech, requiredSeconds, schedule, scheduleWithMarks, suggestLines, syncDialogue } from "./dialoguePlan";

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

describe("Quick Movie prompt edits",()=>{
  const prompt='Both speak natural Erbil Sorani.\nWoman: “بەڕاستی؟ گاڵتە دەکەیت یان بە جدیتە؟”\nMan: “دەرگاکە بکەرەوە، خۆت دەیبینیت.”\nWoman: “تۆیت؟”';
  const script=extractDialogue(prompt);
  const lines=editLine(suggestLines(script,15,"en",prompt,catalog),0,{voice:"eleven:Maisie"});
  const refresh=(source:string, edited=lines)=>{
    const next=extractDialogue(source);
    return syncDialogue({script,lines:edited},next,suggestLines(next,15,"en",source,catalog),15);
  };
  it("updates the third Sorani line after voice and timing changes",()=>{
    const revised=refresh(prompt.replace("تۆیت؟","ئەوە تۆیت؟"),editLine(lines,0,{endMilliseconds:4000}));
    expect(revised.map(l=>l.text)).toEqual([lines[0].text,lines[1].text,"ئەوە تۆیت؟"]);
    expect(revised[2]).toMatchObject({voice:"eleven:Maisie",language:"ckb",dialect:"Erbil Sorani",endMilliseconds:15000});
    expect(revised[0].endMilliseconds).toBe(4000);
    expect(revised[1].startMilliseconds).toBe(4000);
    expect(revised[0].voice).toBe(revised[2].voice);
    expect(revised[1].endMilliseconds).toBe(revised[2].startMilliseconds);
  });
  it("keeps manual words on untouched lines and custom timings on visual edits",()=>{
    const edited=editLine(lines,0,{text:"سڵاو",endMilliseconds:2200});
    expect(refresh("Outside a house.\n"+prompt,edited)).toEqual(edited);
    const next=refresh(prompt.replace("تۆیت؟","ئەوە تۆیت؟"),edited);
    expect(next[0].text).toBe("سڵاو");
    expect(next[2].text).toBe("ئەوە تۆیت؟");
  });
  it("handles inserted, moved and deleted dialogue without reviving stale words",()=>{
    const next=refresh('Woman: “سڵاو”\n'+prompt.split("\n").reverse().join("\n"));
    expect(next.map(l=>l.text)).toEqual(["سڵاو",lines[2].text,lines[1].text,lines[0].text]);
    expect(next.filter(l=>l.name==="Woman").every(l=>l.voice==="eleven:Maisie")).toBe(true);
    expect(refresh("Outside a house.")).toEqual([]);
    expect(refresh('Man: “دەرگاکە بکەرەوە، خۆت دەیبینیت.”')).toHaveLength(1);
  });
  it("schedules empty time slots around a manual mark when editing or adding",()=>{
    const unscheduled=lines.map((l,i)=>({...l,startMilliseconds:0,endMilliseconds:i===0?4000:0}));
    const result=refresh(prompt.replace("تۆیت؟","ئەوە تۆیت؟"),unscheduled);
    expect(result[0].endMilliseconds).toBe(4000);
    expect(result[1].startMilliseconds).toBe(4000);
    expect(result[1].endMilliseconds).toBeGreaterThan(4000);
    const extra=scheduleWithMarks(unscheduled,[...unscheduled,{...lines[0],text:"Hi"}],15);
    expect(extra[0].endMilliseconds).toBe(4000);
    expect(extra[3].endMilliseconds).toBe(15000);
  });
  it("keeps a middle mark when both neighbouring lines change",()=>{
    const custom=editLine(lines,1,{startMilliseconds:6500,endMilliseconds:12000});
    const result=refresh('Woman: “سڵاو”\nMan: “دەرگاکە بکەرەوە، خۆت دەیبینیت.”\nWoman: “ئەوە تۆیت؟”',custom);
    expect(result.map(x=>[x.startMilliseconds,x.endMilliseconds])).toEqual([[0,6500],[6500,12000],[12000,15000]]);
  });
  it("uses catalog gender for new recurring characters",()=>{
    const expanded={...catalog,voices:[{id:"eleven:Darian",gender:"male"},{id:"eleven:Florence",gender:"female"}]};
    expect(suggestLines(script,15,"en",prompt,expanded).map(l=>l.voice)).toEqual(["eleven:Florence","eleven:Darian","eleven:Florence"]);
  });
});
