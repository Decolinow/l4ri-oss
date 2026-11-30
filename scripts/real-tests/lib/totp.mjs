// RFC 6238 TOTP (SHA-1, 6 digits, 30 second step) for the MFA scenarios: the harness reads the secret the host returns when a transient
// test account enrolls and computes the code itself. Node built-ins only.
import { createHmac } from 'node:crypto';

const ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';

/** Decodes an RFC 4648 base32 string (padding and spaces ignored). */
export function base32Decode(text) {
  let bits = '';
  for (const char of String(text).toUpperCase().replace(/[\s=]/g, '')) {
    const index = ALPHABET.indexOf(char);
    if (index < 0) throw new Error('not a base32 secret');
    bits += index.toString(2).padStart(5, '0');
  }
  const bytes = [];
  for (let i = 0; i + 8 <= bits.length; i += 8) bytes.push(parseInt(bits.slice(i, i + 8), 2));
  return Buffer.from(bytes);
}

/** The code of a base32 secret at a time (ms since the epoch), `stepOffset` steps away from it. */
export function totp(secret, { time = Date.now(), stepOffset = 0, digits = 6, period = 30 } = {}) {
  const counter = Math.floor(time / 1000 / period) + stepOffset;
  const message = Buffer.alloc(8);
  message.writeBigUInt64BE(BigInt(counter));
  const hmac = createHmac('sha1', base32Decode(secret)).update(message).digest();
  const offset = hmac[hmac.length - 1] & 0x0f;
  const value = ((hmac[offset] & 0x7f) << 24) | (hmac[offset + 1] << 16) | (hmac[offset + 2] << 8) | hmac[offset + 3];
  return String(value % 10 ** digits).padStart(digits, '0');
}

const lastStep = new Map();
const realSleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** Forgets the step recorded for a secret (a test helper: the next freshCode behaves as the first one). */
export function resetFreshCodes() {
  lastStep.clear();
}

/**
 * A code the host has not seen yet for this secret, and that stays valid long enough to be sent. The host refuses a code from a time step
 * it already accepted (replay protection), so a second use of the secret inside the same 30 second step waits for the next step instead of
 * failing at random. A code computed in the last `minRemainingMs` of a step could expire (or cross the host's window) before it arrives,
 * so that case waits for the next step too. Call it BEFORE the request whose answer the code goes into (a login challenge, for example), so
 * the wait does not age that request. `now` and `sleep` are injectable for the unit tests; `onWait` receives { reason, ms }.
 */
export async function freshCode(secret, { period = 30, minRemainingMs = 3000, now = Date.now, sleep = realSleep, onWait } = {}) {
  const periodMs = period * 1000;
  const used = lastStep.get(secret);
  let step = Math.floor(now() / periodMs);
  const waitFor = async (reason, ms) => {
    onWait?.({ reason, ms });
    await sleep(ms);
    step = Math.floor(now() / periodMs);
  };
  if (used !== undefined && step <= used) await waitFor('the host already accepted a code of this step', (used + 1) * periodMs - now() + 500);
  const remaining = (step + 1) * periodMs - now();
  if (remaining < minRemainingMs) await waitFor('the current step is about to end', remaining + 500);
  lastStep.set(secret, step);
  return totp(secret, { time: now(), period });
}
