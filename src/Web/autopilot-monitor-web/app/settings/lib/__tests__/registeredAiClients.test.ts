import { describe, expect, it } from "vitest";
import fs from "node:fs";
import path from "node:path";
import { COPILOT_CALLBACK_URL, MCP_SERVER_URL } from "@/lib/config";
import type { McpClientRegistrationItem, McpClientRegistrationListResponse } from "@/lib/generated/wire-types.generated";
import { aiClientEntries, copilotSetup, isCopilotRegistration } from "../registeredAiClients";

function registration(name: string, redirectUri: string): McpClientRegistrationItem {
  const registrationId = name.toLowerCase().replace(/[^a-z0-9]/g, "").padEnd(32, "0").slice(0, 32);
  return { registrationId, clientId: `amc_${registrationId}`, name, redirectUri, createdBy: "admin@contoso.com", createdUtc: "2026-12-04T09:00:00Z" };
}

function list(maxRegistrations: number, registrations: McpClientRegistrationItem[], enabled = true): McpClientRegistrationListResponse {
  return { enabled, maxRegistrations, serverUrl: MCP_SERVER_URL, registrations };
}

const copilot = registration("Microsoft 365 Copilot", COPILOT_CALLBACK_URL);
const own = registration("Team AI", "https://ai.contoso.com/oauth/callback");

describe("isCopilotRegistration", () => {
  it("goes by the callback, never by the name", () => {
    expect(isCopilotRegistration(registration("Copilot for the team", COPILOT_CALLBACK_URL))).toBe(true);
    expect(isCopilotRegistration(registration("Microsoft 365 Copilot", "https://ai.contoso.com/oauth/callback"))).toBe(false);
  });

  it("ignores case, as the backend does when it refuses a callback that is already registered", () => {
    expect(isCopilotRegistration({ redirectUri: COPILOT_CALLBACK_URL.toUpperCase() })).toBe(true);
    expect(isCopilotRegistration({ redirectUri: ` ${COPILOT_CALLBACK_URL} ` })).toBe(true);
  });

  it("takes no other address of the same host", () => {
    expect(isCopilotRegistration({ redirectUri: `${COPILOT_CALLBACK_URL}/other` })).toBe(false);
    expect(isCopilotRegistration({ redirectUri: COPILOT_CALLBACK_URL.replace("/v1.0/", "/v2.0/") })).toBe(false);
  });
});

describe("aiClientEntries", () => {
  it("offers both entries while nothing is registered, and explains nothing yet", () => {
    expect(aiClientEntries(list(1, []))).toEqual({ copilot: null, offerCopilot: true, offerOther: true, showOwnClientGuide: false });
  });

  it("shows the Copilot steps and offers nothing more once Copilot holds the only place", () => {
    expect(aiClientEntries(list(1, [copilot]))).toEqual({ copilot, offerCopilot: false, offerOther: false, showOwnClientGuide: false });
  });

  it("offers no Copilot entry when a client of the organization's own holds the only place", () => {
    expect(aiClientEntries(list(1, [own]))).toEqual({ copilot: null, offerCopilot: false, offerOther: false, showOwnClientGuide: true });
  });

  it("offers Copilot next to a client of the organization's own while a place is free", () => {
    expect(aiClientEntries(list(3, [own]))).toEqual({ copilot: null, offerCopilot: true, offerOther: true, showOwnClientGuide: true });
  });

  it("never offers Copilot twice, and keeps the other entry while a place is free", () => {
    expect(aiClientEntries(list(3, [copilot]))).toEqual({ copilot, offerCopilot: false, offerOther: true, showOwnClientGuide: false });
    expect(aiClientEntries(list(3, [copilot, own]))).toEqual({ copilot, offerCopilot: false, offerOther: true, showOwnClientGuide: true });
  });

  it("offers nothing at the limit, whatever is registered", () => {
    expect(aiClientEntries(list(2, [copilot, own]))).toEqual({ copilot, offerCopilot: false, offerOther: false, showOwnClientGuide: true });
  });

  it("offers nothing while registration is switched off on the platform, and still explains what is registered", () => {
    expect(aiClientEntries(list(3, [], false))).toEqual({ copilot: null, offerCopilot: false, offerOther: false, showOwnClientGuide: false });
    expect(aiClientEntries(list(3, [copilot, own], false))).toEqual({ copilot, offerCopilot: false, offerOther: false, showOwnClientGuide: true });
  });
});

describe("copilotSetup", () => {
  const setup = copilotSetup(MCP_SERVER_URL, copilot.clientId);
  const pasted = (fields: typeof setup.oauthClient) => Object.fromEntries(fields.filter((f) => f.paste).map((f) => [f.label, f.value]));

  it("gives the OAuth client form the server's base URL, the client ID and the three endpoints", () => {
    expect(pasted(setup.oauthClient)).toEqual({
      "Base URL": "https://mcp.autopilotmonitor.com",
      "Client ID": copilot.clientId,
      "Authorization endpoint": "https://mcp.autopilotmonitor.com/oauth/authorize",
      "Token endpoint": "https://mcp.autopilotmonitor.com/oauth/token",
      "Refresh endpoint": "https://mcp.autopilotmonitor.com/oauth/token",
    });
  });

  it("gives the connector form the MCP endpoint and the two public pages in the form the site serves", () => {
    expect(pasted(setup.connector)).toEqual({
      "MCP endpoint URL": "https://mcp.autopilotmonitor.com/mcp",
      "Privacy policy URL": "https://www.autopilotmonitor.com/privacy/",
      "Terms of use URL": "https://www.autopilotmonitor.com/terms/",
    });
  });

  it("names the endpoints the MCP server answers", () => {
    const oauth = fs.readFileSync(path.resolve(__dirname, "../../../../../../McpServer/autopilot-monitor-mcp/src/oauth.ts"), "utf8");
    expect(oauth).toContain("router.get('/oauth/authorize'");
    expect(oauth).toContain("router.post('/oauth/token'");
  });

  it("takes a server URL with or without a trailing slash", () => {
    expect(copilotSetup("https://mcp.example.test/mcp/", "amc_x").oauthClient[0]).toEqual({ label: "Base URL", value: "https://mcp.example.test", paste: true });
  });

  it("asks for a client secret of any text, because Microsoft's form wants one and the server reads none", () => {
    expect(setup.oauthClient.find((f) => f.label === "Client secret")).toEqual({
      label: "Client secret",
      value: "any text; the form asks for one, Autopilot Monitor does not use it",
      paste: false,
    });
  });
});
