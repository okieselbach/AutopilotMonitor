import { apiErrorFromResponse } from "@/lib/apiClient";
import { classifyAuthMeRefusal } from "@/lib/authMeRefusal";

/**
 * auth/me, asked again once with a new token when the backend wants one. A role granted or rebound after the
 * caller's token was issued counts only for a token issued after it (D-462), so auth/me answers 401
 * `FreshTokenRequired` instead of a user without that role. Entra hands out a new token silently
 * (`forceRefresh`), and the role shows on this page load, as signing out and in again would show it.
 *
 * Exactly one retry: a second refusal goes to the usual refusal handling (claim-only user info), never into a loop.
 * A new token that cannot be had fails like the cached one would: when Entra wants an interactive sign-in for it
 * (sign-in frequency, an expired refresh token), the caller redirects, and the token that sign-in brings follows
 * the grant.
 *
 * @param request auth/me with the given access token
 * @param token the access token: the cached one, or with `forceRefresh` a new one from Entra
 * @param prefetched the page load's prefetched answer to the cached token, if any. A 200 is the answer, a refusal
 *   that asks for a new token goes straight to it (one 401 per page load); any other answer is asked again, as a
 *   failure may be passing.
 */
export async function fetchAuthMeWithFreshToken(
  request: (accessToken: string) => Promise<Response>,
  token: (forceRefresh: boolean) => Promise<string>,
  prefetched: Response | null = null,
): Promise<Response> {
  if (prefetched?.ok) return prefetched;
  if (prefetched && (await asksForFreshToken(prefetched))) return request(await token(true));
  const first = await request(await token(false));
  if (!(await asksForFreshToken(first))) return first;
  return request(await token(true));
}

/** Reads a copy of the body, so the caller still reads the response it gets back. */
async function asksForFreshToken(response: Response): Promise<boolean> {
  if (response.status !== 401) return false;
  return classifyAuthMeRefusal(await apiErrorFromResponse(response.clone()))?.kind === "freshTokenRequired";
}
