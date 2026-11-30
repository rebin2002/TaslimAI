import { beforeEach, describe, expect, it, vi } from "vitest";
import { departments } from "@/lib/data";

const { notFound, requireAuthenticatedPage } = vi.hoisted(() => ({
  notFound: vi.fn((): never => {
    throw new Error("NEXT_NOT_FOUND");
  }),
  requireAuthenticatedPage: vi.fn(),
}));

vi.mock("next/navigation", () => ({ notFound }));
vi.mock("@/lib/serverAuth", () => ({ requireAuthenticatedPage }));
vi.mock("@/components/ProtectedPage", () => ({ ProtectedPage: () => null }));
vi.mock("@/app/placeholder-page", () => ({ PlaceholderPage: () => null }));

import DepartmentRootPage from "./page";

const authorizedDepartmentSlugs = [
  "media",
  "business",
  "marketing",
  "personal",
  "education",
  "development",
] as const;

describe("department root route authorization", () => {
  beforeEach(() => {
    requireAuthenticatedPage.mockReset();
    requireAuthenticatedPage.mockResolvedValue(undefined);
    notFound.mockClear();
  });

  it("keeps the explicit authorization set aligned with the complete registry", () => {
    expect(departments.map(({ id }) => id)).toEqual(authorizedDepartmentSlugs);
  });

  it.each(authorizedDepartmentSlugs)(
    "requires server authentication for the /%s department root",
    async (department) => {
      await DepartmentRootPage({ params: Promise.resolve({ department }) });

      expect(requireAuthenticatedPage).toHaveBeenCalledOnce();
      expect(requireAuthenticatedPage).toHaveBeenCalledWith(`/${department}`);
      expect(notFound).not.toHaveBeenCalled();
    },
  );

  it("preserves not-found behavior for unknown slugs before checking authentication", async () => {
    await expect(
      DepartmentRootPage({ params: Promise.resolve({ department: "unknown-department" }) }),
    ).rejects.toThrow("NEXT_NOT_FOUND");

    expect(notFound).toHaveBeenCalledOnce();
    expect(requireAuthenticatedPage).not.toHaveBeenCalled();
  });
});
