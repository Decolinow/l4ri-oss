import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'src');

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

// One loading indicator: LariLoader. A button or a table shows its own progress through its `loading` prop.
describe('loader guard', () => {
  it('keeps the antd Spin out of the screens', () => {
    const offences = walk(sourceRoot)
      .filter((file) => file.endsWith('.tsx'))
      .filter((file) => /<Spin\b/.test(fs.readFileSync(file, 'utf8')))
      .map((file) => path.relative(sourceRoot, file).split(path.sep).join('/'));
    assert.deepEqual(offences, []);
  });
});
