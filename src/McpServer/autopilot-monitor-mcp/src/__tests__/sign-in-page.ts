/**
 * What the OAuth tests share about the confirmation page: reading the page an authorize request
 * answers, pressing Continue as the browser that received it, and the proxy state of a sign-in that
 * passed the confirmation step. The oauth module comes from the test file, which loads it only after
 * pinning its environment.
 */
type OAuth = Pick<typeof import('../oauth.js'), 'signState' | 'newBrowserBinding'>;

export interface ShownPage {
  status: number;
  headers: Headers;
  html: string;
  /** The signed value of the page's form. */
  ticket: string;
  /** The cookie of the page as a browser sends it back: `name=value`. */
  cookie: string;
  /** The attributes the cookie was set with, lower-cased. */
  cookieAttributes: string[];
  /** Where Cancel leads. */
  cancel: string;
}

/** An attribute value as the page encodes it, read back. */
const decoded = (attribute: string | undefined) =>
  (attribute ?? '').replace(/&#(\d+);/g, (_, code: string) => String.fromCharCode(Number(code)));

/** GETs an authorize URL and reads the confirmation page it answers. */
export async function openPage(url: string | URL, headers: Record<string, string> = {}): Promise<ShownPage> {
  const res = await fetch(url, { redirect: 'manual', headers });
  const html = await res.text();
  const [cookie = '', ...attributes] = (res.headers.getSetCookie()[0] ?? '').split(/;\s*/);
  return {
    status: res.status,
    headers: res.headers,
    html,
    cookie,
    cookieAttributes: attributes.map((a) => a.toLowerCase()),
    ticket: decoded(/name="t" value="([^"]*)"/.exec(html)?.[1]),
    cancel: decoded(/<a href="([^"]*)">Cancel<\/a>/.exec(html)?.[1]),
  };
}

/** Posts the form of a page: Continue, pressed in a browser that holds `cookie` (or none). */
export function pressContinue(baseUrl: string, ticket: string, cookie?: string): Promise<Response> {
  return fetch(`${baseUrl}/oauth/authorize/confirm`, {
    method: 'POST',
    redirect: 'manual',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded', ...(cookie ? { Cookie: cookie } : {}) },
    body: new URLSearchParams({ t: ticket }).toString(),
  });
}

/**
 * The proxy state of a sign-in that passed the confirmation step, and the cookie of the browser that
 * confirmed it. Such a sign-in named this server as its resource unless the payload says otherwise.
 */
export function confirmedState(
  oauth: OAuth,
  payload: Omit<Parameters<OAuth['signState']>[0], 'browser'>,
): { state: string; cookie: string } {
  const { cookieName, cookieValue, browser } = oauth.newBrowserBinding();
  return { state: oauth.signState({ resource: 'own', ...payload, browser }), cookie: `${cookieName}=${cookieValue}` };
}
