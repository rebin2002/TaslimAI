import {describe,expect,it,vi} from "vitest";
import {briefOutput,defaults,eligible,price,reviewQuick,type Menu} from "./movieOutput";
import {request} from "./api";
vi.mock("./api",()=>({request:vi.fn()}));

const menu:Menu={managed:true,options:[
  {quality:"Fast",resolution:"720p",maximum:15,amounts:{5:0.25,15:0.75}},
  {quality:"Standard",resolution:"720p",maximum:30,amounts:{5:0.6,30:3.6}},
  {quality:"Cinematic",resolution:"2160p",maximum:30,amounts:{5:4.2}}
]};

describe("Movie output choices",()=>{
  it("retains existing finish controls only for untouched Full projects without tier routing",()=>{
    const unmanaged={managed:false,options:[]};
    expect(briefOutput("Full",unmanaged,defaults,false)).toBeUndefined();
    expect(briefOutput("Full",unmanaged,defaults,true)).toEqual(defaults);
    expect(briefOutput("Full",menu,defaults,false)).toEqual(defaults);
    expect(briefOutput("Quick",unmanaged,defaults,false)).toEqual(defaults);
    expect(briefOutput("Quick",null,defaults,true)).toEqual(defaults);
  });
  it("preserves one 30-second request and only offers priced matches",()=>{
    expect(eligible(menu,{},30)).toEqual([menu.options[1]]);
    expect(price(menu,defaults,30,"9:16")).toBe("$3.60");
    expect(eligible(menu,{...defaults,quality:"Fast"},30)).toHaveLength(0);
  });
  it("does not lower resolution, replace quality or ignore unavailable prices",()=>{
    expect(eligible(menu,{...defaults,resolution:"2160p"},5)).toHaveLength(0);
    expect(eligible(menu,{quality:"Cinematic"},30)).toHaveLength(0);
    expect(eligible(menu,{},5,"1:1")).toHaveLength(0);
    for (const seconds of [0,3,5.5,31,7200]) expect(eligible(menu,{},seconds)).toHaveLength(0);
  });
  it("supports planning without implying a valid price",()=>{
    const draft={managed:false,options:[{...menu.options[1],amounts:{}}]};
    expect(eligible(draft,defaults,30)).toHaveLength(1);
    expect(price(draft,defaults,30,"16:9")).toBeNull();
    expect(eligible(null,defaults,30)).toHaveLength(0);
  });
  it("sends a separate explicit paid confirmation with the quoted fingerprint",async()=>{
    await reviewQuick("movie-id");
    await reviewQuick("movie-id",{maximumUsd:3.6,fingerprint:"checked"});
    const bodies=vi.mocked(request).mock.calls.map(call=>JSON.parse(String(call[1]?.body)));
    expect(bodies).toEqual([{confirm:false},{confirm:true,maximumUsd:3.6,fingerprint:"checked"}]);
  });
});
