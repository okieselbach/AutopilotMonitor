import { COPILOT_CALLBACK_URL, sitePageUrl } from "@/lib/config";
import type { McpClientRegistrationItem, McpClientRegistrationListResponse } from "@/lib/generated/wire-types.generated";

/** The name a Copilot registration gets from the portal; the sign-in's confirmation page shows it. */
export const COPILOT_REGISTRATION_NAME = "Microsoft 365 Copilot";

/**
 * Whether a registration is the tenant's Copilot registration: it carries the callback Microsoft uses for
 * Microsoft 365 Copilot, whatever it is named. Compared the way the backend compares callbacks when it
 * refuses a second registration of the same one (case ignored).
 */
export function isCopilotRegistration(registration: Pick<McpClientRegistrationItem, "redirectUri">): boolean {
  return registration.redirectUri.trim().toLowerCase() === COPILOT_CALLBACK_URL.toLowerCase();
}

/** What Settings → Tenant → AI Integration offers and explains below the list of registrations. */
export interface AiClientEntries {
  /** The tenant's Copilot registration: its setup steps are shown. */
  copilot: McpClientRegistrationItem | null;
  /** "Register Microsoft 365 Copilot": a place is free and Copilot is not registered yet. */
  offerCopilot: boolean;
  /** The form for a client the organization hosts itself: a place is free. */
  offerOther: boolean;
  /** The guide for a client the organization hosts itself: one is registered. */
  showOwnClientGuide: boolean;
}

/**
 * Nothing is offered that the backend would refuse: no entry while registration is switched off on the
 * platform or once the tenant's places are used up, and no second Copilot registration.
 */
export function aiClientEntries(list: McpClientRegistrationListResponse): AiClientEntries {
  const copilot = list.registrations.find(isCopilotRegistration) ?? null;
  const placeFree = list.enabled && list.registrations.length < list.maxRegistrations;
  return {
    copilot,
    offerCopilot: placeFree && copilot === null,
    offerOther: placeFree,
    showOwnClientGuide: list.registrations.some((r) => !isCopilotRegistration(r)),
  };
}

/** One field of a Microsoft form: a value to paste as it stands, or what to choose there. */
export interface CopilotSetupField {
  label: string;
  value: string;
  paste: boolean;
}

/** What a Tenant Admin enters at Microsoft to finish a Copilot registration, form by form. */
export interface CopilotSetup {
  /** Teams Developer Portal → Tools → OAuth client registration. */
  oauthClient: CopilotSetupField[];
  /** Microsoft 365 admin center → Copilot → Connectors. */
  connector: CopilotSetupField[];
}

/**
 * The values of both forms for the registration with `clientId`. The OAuth endpoints live below the MCP
 * server's base URL, which is `serverUrl` without its /mcp path. Microsoft's form asks for a client secret;
 * the server issues none and reads none, so any text goes there.
 */
export function copilotSetup(serverUrl: string, clientId: string): CopilotSetup {
  const base = serverUrl.replace(/\/mcp\/?$/, "");
  const paste = (label: string, value: string): CopilotSetupField => ({ label, value, paste: true });
  const choose = (label: string, value: string): CopilotSetupField => ({ label, value, paste: false });
  return {
    oauthClient: [
      paste("Base URL", base),
      choose("Restrict usage by org", "My organization only"),
      choose("Restrict usage by app", "Any Teams app"),
      paste("Client ID", clientId),
      choose("Client secret", "any text; the form asks for one, Autopilot Monitor does not use it"),
      paste("Authorization endpoint", `${base}/oauth/authorize`),
      paste("Token endpoint", `${base}/oauth/token`),
      paste("Refresh endpoint", `${base}/oauth/token`),
      choose("Scope", "leave empty"),
      choose("Enable PKCE", "on"),
    ],
    connector: [
      paste("MCP endpoint URL", serverUrl),
      paste("Privacy policy URL", sitePageUrl("/privacy")),
      paste("Terms of use URL", sitePageUrl("/terms")),
      choose("Authentication type", "OAuth 2.0"),
      choose("Reference ID", "the OAuth client registration ID from step 1"),
    ],
  };
}
