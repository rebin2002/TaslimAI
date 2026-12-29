import { describe, expect, it } from "vitest";
import { actionBrief, chaseScripts, pursuit } from "./actionComparison";
import { estimateMs, extractDialogue, syncDialogue } from "./dialoguePlan";

describe("Gate chase comparison",()=>{
  it.each(chaseScripts)("prepares $label with explicit casting and identical blocking",({code,dialect,text})=>{
    const brief=actionBrief(code)!;
    expect(brief.description).toBe(pursuit);
    expect(brief.speakers[0]).toMatchObject({name:"Dilan",text,dialect,language:code==="ku" ? "ckb" : code,voice:""});
    const lines=syncDialogue({script:[],lines:brief.speakers},extractDialogue(brief.description),[],10);
    expect(lines).toEqual(brief.speakers);
    expect(estimateMs(text)).toBeLessThanOrEqual(brief.speakers[0].endMilliseconds-brief.speakers[0].startMilliseconds);
    expect(brief.speakers[0].endMilliseconds).toBeLessThan(7000);
  });
  it("separates all three languages in a single take with room for braking",()=>{
    const lines = actionBrief("mixed")!.speakers;
    expect(lines.map(l => l.language)).toEqual(["ar","ckb","en"]);
    for (const [i,line] of lines.entries()) {
      expect(line.startMilliseconds).toBeGreaterThanOrEqual(lines[i-1]?.endMilliseconds ?? 0);
      expect(estimateMs(line.text)).toBeLessThanOrEqual(line.endMilliseconds-line.startMilliseconds);
      expect(line.endMilliseconds).toBeLessThan(7000);
    }
  });
  it("keeps normal briefs empty",()=>expect(actionBrief("other")).toBeNull());
});
