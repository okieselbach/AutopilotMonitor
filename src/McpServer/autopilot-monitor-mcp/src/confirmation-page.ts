/**
 * The confirmation page of the OAuth proxy: what a browser sees before a sign-in whose result goes to
 * an address on the web (a vendor's callback or a tenant registration's own), never for a loopback
 * address. Every client of this proxy signs in through one Entra app, so Entra's own consent names
 * that app and never the client. This page names it, the MCP server the sign-in is for, and where the
 * result goes (D-466).
 *
 * The page is text and one form. It runs no script and loads nothing, its only style is the sheet
 * below, admitted by hash. What it shows comes from the redirect list or from the registration and is
 * encoded here; nothing a request brought stands in the page as markup.
 */
import crypto from 'node:crypto';

export interface ConfirmationPage {
  /** The assistant as the redirect list names it, or the name a tenant registration carries. */
  name: string;
  /** A tenant registration: the page says who registered the client instead of vouching for the name. */
  registered: boolean;
  /** The MCP server this sign-in grants access through: this server's own address, host and path. */
  server: { host: string; path: string };
  /** Where the sign-in result goes: host and path, never the query. */
  target: { host: string; path: string };
  /** The signed value Continue posts back. */
  ticket: string;
  /** The checked redirect address carrying the OAuth refusal: where Cancel leads. */
  cancelUrl: string;
}

/** Where the form posts; the route of the same path answers it. */
export const CONFIRM_PATH = '/oauth/authorize/confirm';

const STYLE = `
*{box-sizing:border-box}
html{font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,"Helvetica Neue",Arial,sans-serif;font-size:16px;line-height:1.5;-webkit-text-size-adjust:100%}
body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;padding:24px 16px;background:#f9fafb;color:#111827}
.card{width:100%;max-width:30rem;background:#fff;border:1px solid #e5e7eb;border-radius:12px;padding:28px 28px 24px;box-shadow:0 1px 2px rgba(0,0,0,.05)}
.brand{display:flex;align-items:center;gap:10px;margin:0 0 20px;font-size:.9375rem;font-weight:700;letter-spacing:-.015em;color:#111827}
.brand svg{flex:none}
h1{margin:0 0 12px;font-size:1.25rem;line-height:1.3;font-weight:600}
.lead{margin:0 0 20px;color:#374151}
.facts{margin:0 0 20px;padding:12px 14px;border:1px solid #e5e7eb;border-radius:8px;background:#f9fafb}
.facts div{display:flex;flex-wrap:wrap;gap:2px 12px;padding:4px 0}
.facts dt{flex:0 0 9.5rem;color:#6b7280;font-size:.875rem}
.facts dd{flex:1 1 12rem;margin:0;font-size:.875rem;font-weight:500;overflow-wrap:break-word}
.facts .note{display:block;font-weight:400;color:#6b7280}
.warn{margin:0 0 24px;padding:10px 12px;border:1px solid #fde68a;border-radius:8px;background:#fffbeb;color:#92400e;font-size:.875rem}
.actions{display:flex;flex-wrap:wrap;gap:10px}
.actions button,.actions a{flex:1 1 11.5rem;display:inline-block;text-align:center;padding:10px 16px;border-radius:8px;font:inherit;font-size:.9375rem;font-weight:500;text-decoration:none;cursor:pointer}
.actions button{border:1px solid #16a34a;background:#16a34a;color:#fff}
.actions button:hover{background:#15803d;border-color:#15803d}
.actions a{border:1px solid #d1d5db;background:#fff;color:#374151}
.actions a:hover{background:#f3f4f6}
.actions button:focus-visible,.actions a:focus-visible{outline:2px solid #16a34a;outline-offset:2px}
.foot{margin:20px 0 0;font-size:.8125rem;color:#6b7280}
@media (prefers-color-scheme:dark){
body{background:#111827;color:#f3f4f6}
.card{background:#1f2937;border-color:#374151;box-shadow:none}
.brand{color:#f3f4f6}
.lead{color:#d1d5db}
.facts{background:#111827;border-color:#374151}
.facts dt,.facts .note,.foot{color:#9ca3af}
.warn{background:#451a03;border-color:#92400e;color:#fde68a}
.actions a{background:#1f2937;border-color:#4b5563;color:#e5e7eb}
.actions a:hover{background:#374151}
}
`;

/** The one style sheet the page's policy admits: a sheet injected into the page is none. */
const STYLE_HASH = `sha256-${crypto.createHash('sha256').update(STYLE).digest('base64')}`;

/** The product's mark, as the portal draws it (components/BrandMark.tsx of the web app). */
const BRAND_MARK =
  '<svg width="24" height="22" viewBox="0 0 209 191" fill="none" xmlns="http://www.w3.org/2000/svg" aria-hidden="true">' +
  '<path d="M0 180.201L208.401 190.502L188.157 76.2438L5.48363e-06 0L0 180.201Z" fill="#33B161"/></svg>';

const REGISTERED_NAME_CAP = 80;

function escapeHtml(value: string): string {
  return value.replace(/[&<>"']/g, (c) => `&#${c.charCodeAt(0)};`);
}

/** An address as the page shows it, with a break opportunity after every slash so a long path wraps inside a narrow popup. */
function addressHtml(address: { host: string; path: string }): string {
  return escapeHtml(`${address.host}${address.path}`).replace(/\//g, '/<wbr>');
}

/**
 * The name of a tenant registration as the page shows it. Whoever registered the client chose it, so
 * it is the one free text on the page: control and format characters go (a direction override would
 * let a name rearrange the line it stands in), whitespace collapses, and the length is capped.
 */
function registeredName(name: string): string {
  const plain = name.replace(/[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]/gu, '').replace(/\s+/g, ' ').trim();
  if (plain === '') return 'Unnamed client';
  return plain.length > REGISTERED_NAME_CAP ? `${plain.slice(0, REGISTERED_NAME_CAP)}...` : plain;
}

/**
 * The response headers of the page. Nothing loads and nothing runs, the one style sheet is admitted by
 * its hash, and the page is never framed, so a click on Continue is a click the user saw.
 *
 * No `form-action`. A browser counts every redirect that follows a form post against it, and the
 * answer to this form leaves this server at once: to the sign-in, and from there wherever the sign-in
 * goes on, an organization's own sign-in service for one. Against a list of targets such a sign-in
 * ends without a word (the browser blocks the post and leaves the page as it is), and the list would
 * stop nothing: markup that got into the page could still send the browser away with a link or a
 * refresh. What keeps markup out is the encoding in renderConfirmationPage.
 *
 * No Cross-Origin-Opener-Policy: clients open the sign-in in a popup and watch it close.
 */
export const CONFIRMATION_PAGE_HEADERS: Readonly<Record<string, string>> = {
  'Content-Security-Policy': `default-src 'none'; style-src '${STYLE_HASH}'; frame-ancestors 'none'; base-uri 'none'`,
  'X-Frame-Options': 'DENY',
  'X-Content-Type-Options': 'nosniff',
  'Referrer-Policy': 'no-referrer',
  'Cache-Control': 'no-store',
};

export function renderConfirmationPage(page: ConfirmationPage): string {
  const name = escapeHtml(page.registered ? registeredName(page.name) : page.name);
  const shown = page.registered ? `&ldquo;${name}&rdquo;` : name;
  const lead = page.registered
    ? 'This client will be able to use Autopilot Monitor on your behalf.'
    : `${name} will be able to use Autopilot Monitor on your behalf.`;
  const client = page.registered
    ? `<div><dt>Client</dt><dd>${name}<span class="note">Registered by your organization</span></dd></div>`
    : `<div><dt>Assistant</dt><dd>${name}</dd></div>`;
  // A foreign MCP server that names this one as its authorization server sends its user to this same
  // page; the server address is what tells the two apart. The user of a tenant registration added no
  // server: the admin who registered the client set it up for this one.
  const warn = page.registered
    ? 'Only continue if you just started this connection yourself in that client. If someone sent you a link to this page, choose Cancel.'
    : `Only continue if you just started this connection yourself in ${name}. Choose Cancel if someone sent you a link to this page, or if the server you added in ${name} has a different address.`;
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex">
<title>Connect ${shown} to Autopilot Monitor</title>
<style>${STYLE}</style>
</head>
<body>
<main class="card">
<p class="brand">${BRAND_MARK}<span>Autopilot Monitor</span></p>
<h1>Connect ${shown} to Autopilot Monitor?</h1>
<p class="lead">${lead} It gets the access of the account you sign in with next.</p>
<dl class="facts">
${client}
<div><dt>MCP server</dt><dd>${addressHtml(page.server)}</dd></div>
<div><dt>Sign-in result goes to</dt><dd>${addressHtml(page.target)}</dd></div>
</dl>
<p class="warn">${warn}</p>
<form method="post" action="${CONFIRM_PATH}">
<input type="hidden" name="t" value="${escapeHtml(page.ticket)}">
<div class="actions">
<button type="submit">Continue to sign-in</button>
<a href="${escapeHtml(page.cancelUrl)}">Cancel</a>
</div>
</form>
<p class="foot">You sign in at Microsoft in the next step. Autopilot Monitor never sees your password.</p>
</main>
</body>
</html>
`;
}
