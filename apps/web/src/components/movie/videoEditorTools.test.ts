import { describe, expect, it } from "vitest";
import { chargeable, cropBox, enabled, initial, toolsFor, type Tool } from "./videoEditorTools";

const normal = {local:true,owner:false,generation:true,kit:true};
const owner = {...normal,owner:true};
describe("Video editor",()=>{
  it("has the same eight tools in every Movie Studio language",()=>{
    const all = Object.keys(initial) as Tool[];
    expect(all).toHaveLength(8);
    for (const language of ["ar","ku","en","zh-CN"]) {
      const items = toolsFor(language);
      expect(Object.keys(items)).toEqual(all);
      for (const key of all) {
        expect(items[key].name).toBeTruthy();
        expect(items[key].hint).toBeTruthy();
      }
    }
  });
  it("separates CPU exports from chargeable trials",()=>{
    for (const tool of ["reframe","upscale","hdr","fps","remove"] as const) {
      expect(enabled(tool,initial[tool],normal)).toBe(true);
      expect(chargeable(tool,initial[tool])).toBe(false);
    }
    for (const tool of ["edit","extend","depth","remove"] as const) {
      const value = tool==="remove"?"person":initial[tool];
      expect(enabled(tool,value,normal)).toBe(false);
      expect(enabled(tool,value,owner)).toBe(true);
      expect(enabled(tool,value,{...owner,kit:false,generation:false})).toBe(false);
      expect(enabled(tool,value,{...owner,local:false})).toBe(false);
    }
  });
  it("previews even pixel-aligned crops on both axes",()=>{
    expect(cropBox(1280,720,"1:1",100)).toEqual({width:"56.25%",height:"100%",left:"43.75%",top:"0%"});
    expect(cropBox(720,1280,"1:1",0)).toEqual({width:"100%",height:"56.25%",left:"0%",top:"0%"});
    expect(cropBox(1280,720,"9:16",50).left).toBe("34.53125%");
  });
});
