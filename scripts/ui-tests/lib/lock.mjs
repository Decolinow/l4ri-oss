// Only one live run at a time: the API login is limited to 10 per minute and two runs would fight over the same transient objects.
// The lock is a small JSON file with the process id; a lock whose process is gone is stale and taken over.
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';

export function isAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (error) {
    return error.code === 'EPERM';
  }
}

/** Returns { held: true } when this process now holds the lock, or { held: false, pid } when a live run holds it. */
export function acquireLock(file, { pid = process.pid, alive = isAlive } = {}) {
  mkdirSync(dirname(file), { recursive: true });
  try {
    const other = JSON.parse(readFileSync(file, 'utf8'));
    if (other.pid !== pid && alive(other.pid)) return { held: false, pid: other.pid, since: other.startedAt };
  } catch { /* no lock, or an unreadable one: take it */ }
  writeFileSync(file, JSON.stringify({ pid, startedAt: new Date().toISOString() }));
  return { held: true };
}

export function releaseLock(file) {
  try { rmSync(file, { force: true }); } catch { /* already gone */ }
}
