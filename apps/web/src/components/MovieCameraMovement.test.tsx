// @vitest-environment jsdom
import { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { cameraMoves, cameraSelection, paces, cameraContext } from "@/lib/cameraMoves";
import { CameraMovement } from "./MovieCameraMovement";

vi.mock("./LocaleProvider",()=>({useLocale:()=>({languagePackId:"en"})}));

it("keeps every saved movement and pace recognizable after a language change",()=>{
  const moves=cameraMoves("en");
  expect(new Set(moves.map(m=>m.id)).size).toBe(18);
  for(const move of moves) for(const [pace,suffix] of Object.entries(paces)){
    for(const pack of ["en","ar","ku","zh-CN"])
      expect(cameraSelection(move.text+suffix,pack)).toMatchObject({id:move.id,pace});
  }
  expect(cameraSelection("Locked overhead, drift after the door opens","ku").id).toBe("custom");
  expect(cameraSelection("","ar").id).toBe("auto");
  const context=cameraContext("Pan left.", "Keep the window visible.", "x".repeat(8000));
  expect(context).toHaveLength(8000);
  expect(context.startsWith("Pan left.\nKeep the window visible.")).toBe(true);
});

it("previews a single clip, cancels without changing custom text, then applies or clears explicitly",async()=>{
  const host=document.createElement("div");
  document.body.append(host);
  const root=createRoot(host), onChange=vi.fn();
  const original=HTMLDialogElement.prototype.showModal, close=HTMLDialogElement.prototype.close;
  HTMLDialogElement.prototype.showModal=function(){this.open=true;};
  HTMLDialogElement.prototype.close=function(){this.open=false;};
  const open=()=>act(async()=>host.querySelector("button")!.click());
  const click=(name:string)=>act(async()=>{
    Array.from(document.querySelectorAll("dialog button")).find(b=>b.textContent===name || b.getAttribute("aria-label")===name)!.dispatchEvent(new MouseEvent("click",{bubbles:true}));
  });
  try {
    await act(async()=>root.render(<CameraMovement value="My original move" onChange={onChange}/>));
    await open();
    expect(document.querySelector("dialog textarea")?.textContent).toBe("My original move");
    await click("Static");
    expect(document.querySelector("dialog video")).toBeNull();
    await click("Orbit left");
    expect(document.querySelectorAll("dialog video")).toHaveLength(1);
    await click("Pause previews");
    expect(document.querySelector("dialog video")).toBeNull();
    await click("Close");
    expect(onChange).not.toHaveBeenCalled();
    await open();
    await click("Pan left");
    const select=document.querySelector<HTMLSelectElement>("dialog select")!;
    await act(async()=>{select.value="slow";select.dispatchEvent(new Event("change",{bubbles:true}));});
    expect(document.querySelector("video")?.playbackRate).toBe(.6);
    await click("Apply");
    expect(onChange).toHaveBeenCalledWith("Pan the camera left from a fixed position. Keep the horizon level."+paces.slow);
    await open();
    await click("Auto");
    await click("Apply");
    expect(onChange).toHaveBeenLastCalledWith("");
    expect(document.querySelector("dialog")).toBeNull();
  } finally {
    await act(async()=>root.unmount());
    HTMLDialogElement.prototype.showModal=original;
    HTMLDialogElement.prototype.close=close;
    host.remove();
  }
});
