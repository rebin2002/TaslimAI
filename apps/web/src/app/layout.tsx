import type { Metadata } from "next";
import { AppShell } from "@/components/AppShell";
import { AuthProvider } from "@/components/AuthProvider";
import { LocaleProvider } from "@/components/LocaleProvider";
import { OnboardingGate } from "@/components/OnboardingGate";
import "./globals.css";
import "./auth-recovery.css";
import "./onboarding-first-login.css";
import "./chat.css";
import "./design-system.css";
import "./accessibility.css";

export const metadata: Metadata = {
  title: "Taslim.ai — Make more possible",
  description: "A calm, connected workspace for creating with AI.",
};

export default function RootLayout({ children }: Readonly<{ children: React.ReactNode }>) {
  return (
    <html lang="en" dir="ltr" suppressHydrationWarning>
      <body>
        <LocaleProvider>
          <AuthProvider>
            <AppShell>{children}</AppShell>
            <OnboardingGate />
          </AuthProvider>
        </LocaleProvider>
      </body>
    </html>
  );
}
