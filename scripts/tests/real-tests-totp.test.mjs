// The TOTP helper of the real-test harness (scripts/real-tests/lib/totp.mjs): RFC 4226 and RFC 6238 vectors, base32, and the wait logic of
// freshCode (a step the host already accepted, the last seconds of a step) with an injected clock so no test sleeps.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { base32Decode, freshCode, resetFreshCodes, totp } from '../real-tests/lib/totp.mjs';

// RFC 6238 appendix B, SHA-1, the ASCII secret "12345678901234567890" in base32; the RFC lists 8 digits, the last 6 are the 6-digit code.
const SECRET = 'GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ';
const RFC = [[59, '287082'], [1111111109, '081804'], [1111111111, '050471'], [1234567890, '005924'], [2000000000, '279037'], [20000000000, '353130']];

test('base32 decodes the RFC 4648 vectors, ignores case, spaces and padding, and refuses other characters', () => {
  assert.equal(base32Decode('MZXW6YTBOI======').toString('utf8'), 'foobar');
  assert.equal(base32Decode('mzxw 6ytb oi').toString('utf8'), 'foobar');
  assert.equal(base32Decode(SECRET).toString('utf8'), '12345678901234567890');
  assert.throws(() => base32Decode('MZXW1'), /base32/);
});

test('totp matches the RFC 6238 SHA-1 vectors (6 digits)', () => {
  for (const [seconds, code] of RFC) assert.equal(totp(SECRET, { time: seconds * 1000 }), code, `at ${seconds}`);
});

test('totp keeps the leading zeros, honours stepOffset, period and digits', () => {
  assert.equal(totp(SECRET, { time: 1234567890 * 1000 }), '005924');
  assert.equal(totp(SECRET, { time: 59_000, stepOffset: 1 }), totp(SECRET, { time: 89_000 }));
  assert.equal(totp(SECRET, { time: 59_000, stepOffset: -1 }), totp(SECRET, { time: 29_000 }));
  assert.notEqual(totp(SECRET, { time: 59_000 }), totp(SECRET, { time: 89_000 }));
  assert.equal(totp(SECRET, { time: 59_000, digits: 8 }), '94287082');
  assert.equal(totp(SECRET, { time: 59_000, period: 60 }), totp(SECRET, { time: 1_000, period: 60 }));
});

/** A clock the tests move by hand; sleep advances it instead of waiting. */
function clock(startSeconds) {
  let ms = startSeconds * 1000;
  const slept = [];
  return { now: () => ms, sleep: async (wait) => { slept.push(wait); ms += wait; }, slept, set: (seconds) => { ms = seconds * 1000; } };
}

test('freshCode returns the current code at once on the first use in the middle of a step', async () => {
  resetFreshCodes();
  const c = clock(600 + 5); // 5 s into the step that starts at 600
  const start = c.now();
  assert.equal(await freshCode(SECRET, c), totp(SECRET, { time: start }));
  assert.deepEqual(c.slept, []);
});

test('freshCode waits for the next step when the host already accepted the code of this one, and reports why', async () => {
  resetFreshCodes();
  const c = clock(0);
  c.set(600 + 5); // 5 s into the step that starts at 600
  const waits = [];
  const first = await freshCode(SECRET, { ...c, onWait: (w) => waits.push(w) });
  const second = await freshCode(SECRET, { ...c, onWait: (w) => waits.push(w) });
  assert.notEqual(first, second);
  assert.equal(second, totp(SECRET, { time: 630_000 + 500 }));
  assert.equal(waits.length, 1);
  assert.match(waits[0].reason, /already accepted/);
  assert.equal(c.slept.length, 1);
  assert.ok(c.slept[0] >= 25_000 && c.slept[0] <= 26_000, `slept ${c.slept[0]}`);
  const third = await freshCode(SECRET, c);
  assert.equal(third, totp(SECRET, { time: 660_000 + 500 }), 'a third use moves on to the next step again');
});

test('freshCode waits for the next step when less than the margin of the current step is left', async () => {
  resetFreshCodes();
  const c = clock(0);
  c.set(600 + 28); // 2 s left of the step: below the default 3 s margin
  const waits = [];
  const code = await freshCode(SECRET, { ...c, onWait: (w) => waits.push(w) });
  assert.equal(code, totp(SECRET, { time: 630_000 + 500 }));
  assert.match(waits[0].reason, /about to end/);
  // With a smaller margin the same moment is used as it is.
  resetFreshCodes();
  c.set(600 + 28);
  assert.equal(await freshCode(SECRET, { ...c, minRemainingMs: 1000 }), totp(SECRET, { time: 628_000 }));
});

test('freshCode keeps the steps of different secrets apart', async () => {
  resetFreshCodes();
  const c = clock(0);
  c.set(600 + 5);
  await freshCode(SECRET, c);
  const other = 'MZXW6YTBOI======';
  await freshCode(other, c);
  assert.deepEqual(c.slept, [], 'the second secret has not been used in this step');
});
