import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';
import { findUnnamedIcons } from '../../../scripts/icon-names.mjs';

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'src');

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

describe('icon name guard', () => {
  it('flags an icon that neither hides nor names itself, through aliases and the registry too', () => {
    const source = [
      "import { PlusOutlined, DeleteOutlined as Trash } from '@ant-design/icons';",
      'const Database = lariIcons.knowledge;',
      'export const A = () => <Button icon={<PlusOutlined />}>New</Button>;',
      'export const B = () => <Trash className="x" />;',
      'export const C = () => <Database />;',
      'export const D = () => <lariIcons.api />;',
    ].join('\n');
    assert.deepEqual(findUnnamedIcons(source).map((offence) => offence.what), [
      '<PlusOutlined>', '<Trash>', '<Database>', '<lariIcons.api>',
    ]);
  });

  it('allows a hidden icon, a named one and other components', () => {
    const source = [
      "import { PlusOutlined } from '@ant-design/icons';",
      'export const A = () => <PlusOutlined aria-hidden />;',
      'export const B = () => <PlusOutlined aria-label="Refreshing" />;',
      'export const C = () => <Tag />;',
    ].join('\n');
    assert.deepEqual(findUnnamedIcons(source), []);
  });

  it('finds none in the package source', () => {
    const offences = walk(sourceRoot)
      .filter((file) => /\.(tsx|jsx)$/.test(file))
      .flatMap((file) => findUnnamedIcons(fs.readFileSync(file, 'utf8'), file)
        .map((offence) => `${path.relative(sourceRoot, file)}:${offence.line} ${offence.what}`));
    assert.deepEqual(offences, []);
  });
});
