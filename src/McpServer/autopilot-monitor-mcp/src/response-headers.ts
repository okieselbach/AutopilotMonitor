/**
 * The headers every answer of this server carries, whichever route gives it: the discovery documents,
 * the OAuth proxy, /health, /mcp, a refused body, an unknown path.
 *
 * - `X-Content-Type-Options: nosniff`: an answer is what its Content-Type says. Several refusals repeat
 *   something the request brought (the OAuth error a sign-in came back with, a parameter value that was
 *   not accepted). They are JSON, and with this header no browser reads one as anything else.
 * - `Strict-Transport-Security`: a browser that was here once never asks in the clear again. The
 *   ingress answers plain http with a redirect to https, which leaves the request before that redirect
 *   open. Browsers do more here than pass through: the confirmation page of a sign-in
 *   (confirmation-page.ts) is shown to them and sets a cookie. One year, for this host alone: it has no
 *   subdomains, and preloading is a decision about the whole domain.
 * - No `X-Powered-By`: which framework answers is nothing a caller needs to know.
 */
import type { Express } from 'express';

const BASELINE_RESPONSE_HEADERS: Readonly<Record<string, string>> = {
  'X-Content-Type-Options': 'nosniff',
  'Strict-Transport-Security': 'max-age=31536000',
};

/** Call it before anything that can answer is mounted: no answer leaves without the headers. */
export function applyBaselineResponseHeaders(app: Express): void {
  app.disable('x-powered-by');
  app.use((_req, res, next) => {
    res.set(BASELINE_RESPONSE_HEADERS);
    next();
  });
}
