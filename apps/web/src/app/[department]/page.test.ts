import { beforeEach, describe, expect, it, vi } from "vitest";
import { ProtectedPage } from "@/components/ProtectedPage";
import { PlaceholderPage } from "@/app/placeholder-page";

const { notFound, requireAuthenticatedPage } = vi.hoisted(() => ({
  notFound: vi.fn((): never => { throw new Error("NEXT_NOT_FOUND"); }),
  requireAuthenticatedPage: vi.fn(),
}));

vi.mock("next/navigation", () => ({ notFound }));
vi.mock("@/lib/serverAuth", () => ({ requireAuthenticatedPage }));
vi.mock("@/components/ProtectedPage", () => ({ ProtectedPage: () => null }));
vi.mock("@/app/placeholder-page", () => ({ PlaceholderPage: () => null }));

import DepartmentRootPage from "./page";

describe("department root route authorization", () => {
  beforeEach(() => {
    requireAuthenticatedPage.mockReset();
    notFound.mockClear();
  });

  it.each(["personal", "business", "marketing", "education"])(
    "checks the /%s session before returning the protected placeholder",
    async (department) => {
      const params = Promise.resolve({ department });
      requireAuthenticatedPage.mockRejectedValueOnce(new Error("redirect to sign-in"));
      await expect(DepartmentRootPage({ params })).rejects.toThrow("redirect to sign-in");
      const page = await DepartmentRootPage({ params });
      expect(requireAuthenticatedPage.mock.calls).toEqual([[`/${department}`], [`/${department}`]]);
      expect(page.type).toBe(ProtectedPage);
      expect(page.props.children.type).toBe(PlaceholderPage);
    },
  );

  it("keeps /media public", async () => {
    const page = await DepartmentRootPage({ params: Promise.resolve({ department: "media" }) });
    expect(page.type).toBe(PlaceholderPage);
    expect(requireAuthenticatedPage).not.toHaveBeenCalled();
  });

  it("returns not found for unknown slugs before checking the session", async () => {
    await expect(DepartmentRootPage({ params: Promise.resolve({ department: "unknown-department" }) }))
      .rejects.toThrow("NEXT_NOT_FOUND");
    expect(notFound).toHaveBeenCalledOnce();
    expect(requireAuthenticatedPage).not.toHaveBeenCalled();
  });
});
