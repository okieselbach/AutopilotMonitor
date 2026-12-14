import type { Metadata } from "next";
import { SITE_URL } from "@/lib/config";
import { OPEN_GRAPH_BASE, TWITTER_BASE } from "@/lib/siteMetadata";

const SHARE_TITLE = "AI Analysis for Windows Autopilot – Bring Your Own AI";
// Search snippet and link previews share one text of 150–160 characters (see app/layout.tsx).
const DESCRIPTION =
  "Ask your Windows Autopilot enrollments anything in Claude, ChatGPT, Microsoft 365 Copilot or VS Code via the MCP server. Read-only and included in every plan.";

export const metadata: Metadata = {
  title: "AI Analysis – Ask Your Autopilot Enrollments",
  description: DESCRIPTION,
  keywords: [
    "Windows Autopilot AI analysis",
    "Autopilot MCP server",
    "Model Context Protocol Intune",
    "Intune AI assistant",
    "Claude Autopilot troubleshooting",
    "ChatGPT Intune enrollment",
    "GitHub Copilot MCP Intune",
    "Autopilot enrollment root cause AI",
    "bring your own AI",
  ],
  openGraph: {
    ...OPEN_GRAPH_BASE,
    title: SHARE_TITLE,
    description: DESCRIPTION,
    url: `${SITE_URL}/ai`,
  },
  twitter: {
    ...TWITTER_BASE,
    title: SHARE_TITLE,
    description: DESCRIPTION,
  },
  alternates: {
    canonical: `${SITE_URL}/ai`,
  },
};

export default function AiLayout({ children }: { children: React.ReactNode }) {
  return <>{children}</>;
}
