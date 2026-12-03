/**
 * Sealed refresh tokens and authorization codes for tenant-bound clients (portal registrations,
 * D-280 / D-283 / D-467).
 *
 * A self-hosted client keeps its users' refresh tokens in its own database. An Entra refresh token is
 * bound to user and app but not to a tenant, and the proxy's public token endpoint adds the app's
 * client secret for every caller — so a raw token copied out of that database could be redeemed
 * without the client's `client_id`, past the registration check, and deleting the registration would
 * stop the client but not the copy. The proxy therefore hands such a client its refresh token only
 * sealed: a compact JWE (RFC 7516, `dir` + `A256GCM`) carrying the Entra token together with the
 * registration id. Only this server can open it, and at refresh the registration comes from the
 * envelope, never from a request parameter — a deleted registration ends every token issued through it.
 *
 * The authorization code is sealed for the same reason, one step earlier. A registration confines its
 * sign-ins to its tenant where the code is redeemed: at that tenant's authority, with the `tid` check.
 * Whether a code belongs to a registration, the token endpoint can only learn from the code itself.
 * The request names its client or leaves it out, as its sender pleases, and the Entra link a user
 * followed may be one somebody built on another authority around a state of this server. So the
 * callback of a registration receives the code only inside this envelope, and Entra's own code of
 * such a sign-in never leaves the server.
 *
 * Encrypted, not merely signed: a signed envelope would expose the raw Entra value, which is
 * redeemable on its own. Stateless like the signed client_id: the keys are derived from
 * OAuthStateSigningKey (oauth.ts), so any replica opens any envelope, and rotating that secret ends
 * every sealed value (the users sign in again). Access and ID tokens are untouched Entra JWTs.
 */
import { CompactEncrypt, compactDecrypt, decodeProtectedHeader } from 'jose';

/**
 * One kind of envelope: its key id in the protected header and the payload field that carries the
 * value. A later key change adds a second id instead of breaking the first. The two kinds also use
 * different keys, so neither opens as the other.
 */
interface EnvelopeKind {
  kid: string;
  field: string;
}
const REFRESH_TOKEN: EnvelopeKind = { kid: 'amc-rt-v1', field: 'rt' };
const AUTHORIZATION_CODE: EnvelopeKind = { kid: 'amc-code-v1', field: 'code' };
const REGISTRATION_ID = /^[0-9a-f]{32}$/;

export interface OpenedRefreshToken {
  /** The Entra refresh token. */
  refreshToken: string;
  /** The portal registration the token was issued through. */
  registrationId: string;
}

export interface OpenedAuthorizationCode {
  /** The Entra authorization code. */
  code: string;
  /** The portal registration whose sign-in produced the code. */
  registrationId: string;
}

/** True for a five-part compact JWE with the kind's key id. */
function isSealed(kind: EnvelopeKind, value: string): boolean {
  if (value.split('.').length !== 5) return false;
  try {
    return decodeProtectedHeader(value).kid === kind.kid;
  } catch {
    return false;
  }
}

function seal(kind: EnvelopeKind, key: Uint8Array, value: string, registrationId: string): Promise<string> {
  const payload = new TextEncoder().encode(JSON.stringify({ [kind.field]: value, reg: registrationId }));
  return new CompactEncrypt(payload)
    .setProtectedHeader({ alg: 'dir', enc: 'A256GCM', kid: kind.kid })
    .encrypt(key);
}

/** The sealed value and its registration, or null for a tampered, foreign-key or malformed envelope. */
async function open(kind: EnvelopeKind, key: Uint8Array, sealed: string): Promise<{ value: string; registrationId: string } | null> {
  try {
    const { plaintext, protectedHeader } = await compactDecrypt(sealed, key, {
      keyManagementAlgorithms: ['dir'],
      contentEncryptionAlgorithms: ['A256GCM'],
    });
    if (protectedHeader.kid !== kind.kid) return null;
    const parsed = JSON.parse(new TextDecoder().decode(plaintext)) as Record<string, unknown>;
    const value = parsed[kind.field];
    if (typeof value !== 'string' || !value || typeof parsed.reg !== 'string' || !REGISTRATION_ID.test(parsed.reg)) {
      return null;
    }
    return { value, registrationId: parsed.reg };
  } catch {
    return null;
  }
}

/**
 * True for a refresh token this server sealed. Anything else (an Entra refresh token, garbage) is not
 * an envelope and takes the unsealed path.
 */
export function isSealedRefreshToken(value: string): boolean {
  return isSealed(REFRESH_TOKEN, value);
}

export function sealRefreshToken(key: Uint8Array, refreshToken: string, registrationId: string): Promise<string> {
  return seal(REFRESH_TOKEN, key, refreshToken, registrationId);
}

/** The sealed token and its registration, or null for a tampered, foreign-key or malformed envelope. */
export async function openRefreshToken(key: Uint8Array, value: string): Promise<OpenedRefreshToken | null> {
  const opened = await open(REFRESH_TOKEN, key, value);
  return opened && { refreshToken: opened.value, registrationId: opened.registrationId };
}

/** True for an authorization code this server sealed. An Entra code is not an envelope. */
export function isSealedAuthorizationCode(value: string): boolean {
  return isSealed(AUTHORIZATION_CODE, value);
}

export function sealAuthorizationCode(key: Uint8Array, code: string, registrationId: string): Promise<string> {
  return seal(AUTHORIZATION_CODE, key, code, registrationId);
}

/** The sealed code and its registration, or null for a tampered, foreign-key or malformed envelope. */
export async function openAuthorizationCode(key: Uint8Array, value: string): Promise<OpenedAuthorizationCode | null> {
  const opened = await open(AUTHORIZATION_CODE, key, value);
  return opened && { code: opened.value, registrationId: opened.registrationId };
}
