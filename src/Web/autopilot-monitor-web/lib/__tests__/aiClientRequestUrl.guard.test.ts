import { describe, expect, it } from "vitest";
import fs from "node:fs";
import path from "node:path";
import { AI_CLIENT_REQUEST_URL } from "@/lib/config";

/**
 * The link "Tell us on GitHub" in Settings → Tenant → AI Integration and the link the MCP server names
 * when it refuses a sign-in lead to the same issue form, and the form exists under the name both carry.
 */
const REPO_ROOT = path.resolve(__dirname, "../../../../..");

describe("AI client request form", () => {
  it("is the form the MCP server names", () => {
    const mcpConfig = fs.readFileSync(path.join(REPO_ROOT, "src/McpServer/autopilot-monitor-mcp/src/config.ts"), "utf8");
    expect(mcpConfig).toContain(`export const AI_CLIENT_REQUEST_URL = '${AI_CLIENT_REQUEST_URL}';`);
  });

  it("exists in the repository under the name the link carries", () => {
    const template = new URL(AI_CLIENT_REQUEST_URL).searchParams.get("template");
    expect(template).toBe("ai-client.yml");
    expect(fs.existsSync(path.join(REPO_ROOT, ".github", "ISSUE_TEMPLATE", "ai-client.yml"))).toBe(true);
  });
});
