"use client";
import { useEffect } from "react";
import { useNotificationUnreadCount } from "@/components/ActivityBell";
import { AppHeader } from "@/components/AppHeader";
import { MobileNav } from "@/components/MobileNav";
import { useLocale } from "@/components/LocaleProvider";

export function AppShell({ children }: Readonly<{ children: React.ReactNode }>) {
  useEffect(() => {
    if (typeof window.matchMedia !== "function") return;
    const screen = window.matchMedia("(max-width: 680px)");
    let frame = 0;
    function reveal() {
      if (!screen.matches) return;
      cancelAnimationFrame(frame);
      frame = requestAnimationFrame(() => {
        const field = document.activeElement;
        if (!(field instanceof HTMLElement) || !field.matches(".page-content textarea, .page-content input, .page-content [contenteditable=true]") || field.closest("dialog, [role=dialog]")) return;
        const rect = field.getBoundingClientRect();
        const nav = document.querySelector(".mobile-bottom-nav")?.getBoundingClientRect();
        const viewport = window.visualViewport;
        const bottom = Math.min(nav?.top || innerHeight, viewport ? viewport.offsetTop + viewport.height : innerHeight) - 14;
        const top = Math.max(70, (viewport?.offsetTop ?? 0) + 10);
        if (rect.bottom > bottom && rect.top > top) {
          window.scrollBy({top: Math.min(rect.bottom - bottom, rect.top - top), behavior: "instant"});
        }
      });
    }
    document.addEventListener("focusin", reveal);
    window.visualViewport?.addEventListener("resize", reveal);
    return () => {
      if (frame) cancelAnimationFrame(frame);
      document.removeEventListener("focusin", reveal);
      window.visualViewport?.removeEventListener("resize", reveal);
    };
  }, []);
  const unreadCount = useNotificationUnreadCount();
  const { t } = useLocale();
  return (
    <div className="app-shell">
      <a className="skip-link" href="#main-content">{t("navigation.skipToContent")}</a>
      <AppHeader unreadCount={unreadCount} />
      <main id="main-content" className="page-content" tabIndex={-1}>{children}</main>
      <MobileNav unreadCount={unreadCount} />
    </div>
  );
}
