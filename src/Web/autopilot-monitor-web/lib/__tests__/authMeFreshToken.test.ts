import { describe, expect, it, vi } from "vitest";
import { fetchAuthMeWithFreshToken } from "../authMeFreshToken";

vi.mock("../appInsights", () => ({ trackEvent: vi.fn() }));

/**
 * D-462: a role granted or rebound after the cached token was issued counts only for a newer token, so auth/me answers
 * 401 FreshTokenRequired. The portal gets a new token silently and asks once more: never a loop. A new token that
 * needs an interactive sign-in fails like the cached one, so the caller redirects.
 */
function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
}

const FRESH_TOKEN_TEXT = "The token was issued before the account's role was last granted or rebound; a newer token is required";
const freshTokenRequired = () => json(401, { error: FRESH_TOKEN_TEXT, code: "FreshTokenRequired", correlationId: "c-1" });
const me = () => json(200, { upn: "user@contoso.example", isGlobalReader: true });

function harness(...answers: Array<() => Response>) {
  const sent: string[] = [];
  const request = vi.fn(async (accessToken: string) => {
    sent.push(accessToken);
    const next = answers[Math.min(sent.length - 1, answers.length - 1)];
    return next();
  });
  const token = vi.fn(async (forceRefresh: boolean) => (forceRefresh ? `fresh-${token.mock.calls.length}` : "cached"));
  return { request, token, sent };
}

describe("fetchAuthMeWithFreshToken", () => {
  it("asks once, with the cached token, when auth/me answers", async () => {
    const h = harness(me);

    const response = await fetchAuthMeWithFreshToken(h.request, h.token);

    expect(response.status).toBe(200);
    expect(h.sent).toEqual(["cached"]);
    expect(h.token).toHaveBeenCalledTimes(1);
    expect(h.token).toHaveBeenCalledWith(false);
  });

  it("asks again exactly once, with a new token, when the backend wants one", async () => {
    const h = harness(freshTokenRequired, me);

    const response = await fetchAuthMeWithFreshToken(h.request, h.token);

    expect(response.status).toBe(200);
    expect(await response.json()).toEqual({ upn: "user@contoso.example", isGlobalReader: true });
    expect(h.sent).toEqual(["cached", "fresh-2"]);
    expect(h.token.mock.calls).toEqual([[false], [true]]);
  });

  it("never loops: a second refusal is the answer, its body still readable", async () => {
    const h = harness(freshTokenRequired);

    const response = await fetchAuthMeWithFreshToken(h.request, h.token);

    expect(response.status).toBe(401);
    expect(await response.json()).toMatchObject({ code: "FreshTokenRequired" });
    expect(h.request).toHaveBeenCalledTimes(2);
  });

  it("lets a failure of the new token through, so an interactive sign-in redirects instead of a role-less page", async () => {
    const h = harness(freshTokenRequired, me);
    h.token.mockImplementation(async (forceRefresh: boolean) => {
      if (forceRefresh) throw new Error("interaction_required");
      return "cached";
    });

    await expect(fetchAuthMeWithFreshToken(h.request, h.token)).rejects.toThrow("interaction_required");
    expect(h.sent).toEqual(["cached"]);
  });

  it.each([
    ["another 401", () => json(401, { error: "Unauthorized", code: "Unauthorized" })],
    ["a suspension", () => json(403, { error: "Your tenant has been suspended.", code: "TenantSuspended" })],
    ["the code in a 403", () => json(403, { error: FRESH_TOKEN_TEXT, code: "FreshTokenRequired" })],
    ["a body that is no JSON", () => new Response("<html>Unauthorized</html>", { status: 401 })],
  ])("leaves %s to the usual refusal handling", async (_name, answer) => {
    const h = harness(answer);

    const response = await fetchAuthMeWithFreshToken(h.request, h.token);

    expect(response.status).not.toBe(200);
    expect(h.request).toHaveBeenCalledTimes(1);
    expect(h.token).not.toHaveBeenCalledWith(true);
  });

  it("lets a failure of the cached token through, as before", async () => {
    const h = harness(me);
    h.token.mockRejectedValue(new Error("interaction_required"));

    await expect(fetchAuthMeWithFreshToken(h.request, h.token)).rejects.toThrow("interaction_required");
    expect(h.request).not.toHaveBeenCalled();
  });
});
