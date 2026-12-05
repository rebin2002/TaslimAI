// @vitest-environment jsdom
import React, { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { api, type MovieWorldUsage } from "@/lib/api";
import { StoryboardProductReferences } from "./StoryboardProductReferences";

it("attaches a saved prop to the selected shot and shows its original photo after reopening", async () => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true });
  const element = document.createElement("div");
  let root = createRoot(element);
  const photo = { propId: "fridge", propName: "GREEN black side-by-side", assetId: "asset-2", fileName: "SBS01.webp" };
  const usage: MovieWorldUsage = { id: "usage", entityType: "prop", entityId: photo.propId, movieShotId: "shot-2", movieSceneId: "scene", role: "storyboard-product-reference" };
  const link = vi.spyOn(api, "linkStoryboardProp").mockResolvedValue(usage);
  const unlink = vi.spyOn(api, "unlinkStoryboardProp").mockResolvedValue();
  const refresh = vi.fn(async () => {});
  const draw = (usages: MovieWorldUsage[], canEdit = true) => act(async () => root.render(
    <StoryboardProductReferences projectId="movie" sceneId="scene" shotId="shot-2" photos={[photo]} usages={usages} canEdit={canEdit} onRefresh={refresh} />
  ));
  try {
    await draw([]);
    const picker = element.querySelector("select")!;
    await act(async () => {
      picker.value = photo.propId;
      picker.dispatchEvent(new Event("change", { bubbles: true }));
    });
    await act(async () => element.querySelector("button")!.click());
    expect(link).toHaveBeenCalledExactlyOnceWith("scene", "shot-2", "fridge");
    expect(refresh).toHaveBeenCalledOnce();

    await act(async () => root.unmount());
    root = createRoot(element);
    await draw([usage], false);
    expect(element.querySelector("img")?.getAttribute("src")).toContain("/assets/asset-2/download?inline=true");
    expect(element.textContent).toContain(photo.fileName);
    expect(element.querySelector("button")).toBeNull();
    await draw([usage]);
    await act(async () => element.querySelector("button")!.click());
    expect(unlink).toHaveBeenCalledExactlyOnceWith("shot-2", "usage");
  } finally {
    await act(async () => root.unmount());
    vi.restoreAllMocks();
  }
});
