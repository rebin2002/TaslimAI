// @vitest-environment jsdom
import React, { act } from "react";
import { createRoot } from "react-dom/client";
import { expect, it, vi } from "vitest";
import { translateLanguagePack } from "@/lib/languagePackRegistry";
import type { MovieStoryboardProject, MovieStoryboardShot } from "@/lib/api";
import { StoryboardNavigator } from "./StoryboardNavigator";

vi.mock("./LocaleProvider", () => ({ useLocale: () => ({ t: (key: string, vars?: Record<string, string>) => translateLanguagePack("en", key, vars) }) }));

it("finds and restores a late shot by stable ID, even after navigating away, reordering or removing it", async () => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true });
  const photo = { propId: "fridge", propName: "Side-by-side refrigerator", assetId: "asset", fileName: "product.webp" };
  const board = { propPhotos: [photo], scenes: Array.from({ length: 80 }, (_, n) => ({
    id: "scene-" + n, sequence: n + 1, title: "Interior " + (n + 1), summary: "", continuityNotes: null, durationSeconds: 90,
    shots: Array.from({ length: 12 }, (_, k) => ({
      id: n + "-" + k, sequence: k + 1, description: "Camera angle " + k, durationSeconds: 7, approvalStatus: "Approved",
      candidates: [], cinematography: {}, continuityWarnings: [],
      productUsages: n === 63 && k === 9 ? [{ entityId: photo.propId }] : [],
    } as unknown as MovieStoryboardShot)),
  })) } as MovieStoryboardProject;
  const element = document.createElement("div");
  let root = createRoot(element);
  const onTarget = vi.fn();
  const draw = (key = "project-a") => act(async () => root.render(<StoryboardNavigator key={key} board={board} storageKey={key}
    onTarget={onTarget} renderShot={(_, shot) => <article>{shot.id}</article>} />));
  const search = async (value: string) => {
    const input = element.querySelector("input")!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")!.set!.call(input, value);
      input.dispatchEvent(new Event("input", { bubbles: true }));
    });
  };
  const click = (name: string) => act(async () => {
    const button = [...element.querySelectorAll("button")].find(b => b.textContent?.startsWith(name));
    expect(button).toBeDefined();
    button!.click();
  });
  try {
    await draw();
    expect(element.querySelectorAll("button[aria-expanded]")).toHaveLength(8);
    await search("Scene 64 Shot 10");
    await click("Shot 10");
    expect(onTarget).toHaveBeenLastCalledWith("scene-63", "63-9");
    await search("S٦٤.١٠");
    expect(element.querySelector('[role="status"]')?.textContent).toContain("1 matching shots");
    await search("refrigerator");
    expect(element.querySelectorAll("button[aria-expanded]")).toHaveLength(2);
    await click("Shot 10");
    await click("Shot 10");
    await search("unmatched");
    expect(element.textContent).toContain("No matching scenes or shots");
    await act(async () => root.unmount());
    root = createRoot(element);
    await draw();
    expect(element.querySelector("article")?.textContent).toBe("63-9");
    await click("Next shot");
    expect(element.querySelector("article")?.textContent).toBe("63-10");
    board.scenes.reverse();
    await draw("other-account");
    expect(element.querySelector("article")).toBeNull();
    await draw();
    expect(element.querySelector("article")?.textContent).toBe("63-10");
    const scene = board.scenes.find(s => s.id === "scene-63")!;
    scene.shots = scene.shots.filter(s => s.id !== "63-10");
    await draw("other-account");
    await draw();
    expect(element.querySelector("article")).toBeNull();
  } finally {
    await act(async () => root.unmount());
    window.localStorage.clear();
  }
});
