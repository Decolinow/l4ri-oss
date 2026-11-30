import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';
import { findNativeControls } from '../../../scripts/native-controls.mjs';

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'src');

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

describe('native control guard', () => {
  it('flags select, date and datetime-local controls', () => {
    const source = [
      'export const A = () => <select><option>a</option></select>;',
      'export const B = () => <input type="date" value="" />;',
      "export const C = () => <input type={'datetime-local'} />;",
      "export const D = () => document.createElement('select');",
      'export const E = () => <Input type="date" />;',
    ].join('\n');
    const offences = findNativeControls(source);
    assert.deepEqual(offences.map((offence) => offence.what), [
      '<select>', 'type="date"', 'type="datetime-local"', 'createElement("select")', 'type="date"',
    ]);
  });

  it('allows the hidden file input, text inputs and antd components', () => {
    const source = [
      'export const A = () => <input type="file" hidden />;',
      'export const B = () => <input type="text" />;',
      'export const C = () => <Select options={[]} />;',
      'export const D = () => <DatePicker.RangePicker />;',
    ].join('\n');
    assert.deepEqual(findNativeControls(source), []);
  });

  it('finds none in the package source', () => {
    const offences = walk(sourceRoot)
      .filter((file) => /\.(tsx|jsx)$/.test(file))
      .flatMap((file) => findNativeControls(fs.readFileSync(file, 'utf8'), file)
        .map((offence) => `${path.relative(sourceRoot, file)}:${offence.line} ${offence.what}`));
    assert.deepEqual(offences, []);
  });
});
