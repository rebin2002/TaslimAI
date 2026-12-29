import { describe, it, expect } from "vitest";
import { readDraft, saveDraft, switchCopy, type Draft } from "./campaignDraft";
import { templates } from "./campaign";
const draft: Draft = {
  by:"shop", seconds:15, template:templates.find(item=>item.id==="IQ-001"),
  poster:{product:"Heater",headline:"Edited",offer:"25",dealer:"Erbil",cta:"Call",color:"#0b292a",language:"en",ratio:"9:16"},
  cast:{name:"Actor",look:"Adult",dialect:"US",voice:"Voice",script:"Original"}
};
describe("portable campaign drafts", () => {
  it("restores each language separately without carrying over permissions, assets or quotes", () => {
    const ar = {...draft, ...switchCopy(draft,"ar")};
    expect(ar.cast.voice).toBe("");
    ar.poster.headline = "نص";
    const work = {...ar, ...switchCopy(ar,"en"),approved:true, photo:"private", option:"paid"};
    const resumed = readDraft(saveDraft(work));
    expect(resumed.poster).toEqual(draft.poster);
    expect(resumed.cast).toEqual(draft.cast);
    expect(switchCopy(resumed,"ar").poster.headline).toBe("نص");
    expect(resumed.template?.id).toBe("IQ-001");
    for (const key of ["approved","photo","option"]) expect(resumed).not.toHaveProperty(key);
  });
  it("round trips the full length of the Quick draft benefit", () => {
    const long = {...draft, poster:{...draft.poster, headline:"ن".repeat(280), product:"A".repeat(120)}};
    expect(readDraft(saveDraft(long)).poster).toEqual(long.poster);
  });
  it("rejects arbitrary templates, unsupported durations and oversized fields", () => {
    const raw = JSON.parse(saveDraft(draft));
    for(const bad of [{template:"fake"},{seconds:123},{by:"a".repeat(81)},{poster:{...raw.poster,color:"url(x)"}}])
      expect(()=>readDraft(JSON.stringify({...raw,...bad}))).toThrow();
  });
});
