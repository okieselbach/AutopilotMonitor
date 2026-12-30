import { describe, expect, it } from "vitest";
import fs from "node:fs";
import path from "node:path";
import { DEVICE_API_URL_PROD, LEGACY_DEVICE_HOST_URL_PROD, PORTAL_API_URL_PROD } from "../config";

// The server stores the host a device reported to, and Tenant Management files a tenant by it.
// An address that differs from the server's constant would file every sighting under another one.
describe("backend addresses of the URL registry", () => {
  const constants = fs.readFileSync(
    path.resolve(__dirname, "../../../../Shared/AutopilotMonitor.Shared/Constants.cs"),
    "utf8",
  );
  const serverValue = (name: string) => constants.match(new RegExp(`public const string ${name} = "([^"]+)";`))?.[1];

  it.each([
    ["ApiBaseUrl", LEGACY_DEVICE_HOST_URL_PROD],
    ["DeviceApiBaseUrl", DEVICE_API_URL_PROD],
    ["PortalApiBaseUrl", PORTAL_API_URL_PROD],
  ])("Constants.%s is the same address", (name, registryValue) => {
    expect(serverValue(name)).toBe(registryValue);
  });
});
