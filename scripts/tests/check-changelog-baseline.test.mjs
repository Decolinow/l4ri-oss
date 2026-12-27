// node --test scripts/tests/check-changelog-baseline.test.mjs
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { main, missingFragments } from '../check-changelog.mjs';

test('commits up to changelog/checked-from are not checked again', () => {
  const repo = mkdtempSync(join(tmpdir(), 'changelog-'));
  const git = (...args) => execFileSync('git', ['-C', repo, '-c', 'user.name=t', '-c', 'user.email=t@t.invalid', '-c', 'commit.gpgsign=false', ...args], { encoding: 'utf8' }).trim();
  const commit = (subject) => { git('commit', '--allow-empty', '-q', '-m', subject); return git('rev-parse', 'HEAD'); };
  try {
    git('init', '-q');
    const old = commit('fix: before the review');
    commit('fix: after the review');
    mkdirSync(join(repo, 'changelog'));
    writeFileSync(join(repo, 'changelog', 'checked-from'), `${old}\n`);
    assert.deepEqual(missingFragments(repo, {}).map((p) => p.subject), ['fix: after the review']);
    const errors = [];
    assert.equal(main(['--repo', repo], { out: () => {}, err: (text) => errors.push(text) }), 1);
    assert.match(errors.join(''), /1 commit\(s\) need a changelog fragment/);
    writeFileSync(join(repo, 'changelog', 'checked-from'), `${'0'.repeat(40)}\n`);
    assert.equal(missingFragments(repo, {}).length, 2);
  } finally {
    rmSync(repo, { recursive: true, force: true });
  }
});
