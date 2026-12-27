import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { describe, it } from 'node:test';
import { fileURLToPath } from 'node:url';

const sourceRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..', '..', 'src');

// The dialogs of the package go through LariModal (focus rules, unsaved-changes guard, shared error banner).
// Only these files may use antd's Modal directly, each for a stated reason.
const allowed = new Map([
  ['design-system/components/LariModal.tsx', 'the wrapper itself'],
  ['design-system/hooks/useLariConfirm.ts', 'static confirm dialogs'],
  ['app/frontend/CommandPalette.tsx', 'a search box without header close or footer: the unsaved-changes guard would treat a typed query as lost work'],
  ['features/admin-agents/AgentEditorDialog.tsx', 'full-width editor with its own body layout and a caller-owned close prompt'],
]);

const antModalImport = /import\s*\{[^}]*\bModal\b[^}]*\}\s*from\s*'antd'/;

function walk(directory) {
  return fs.readdirSync(directory, { withFileTypes: true }).flatMap((entry) => {
    const entryPath = path.join(directory, entry.name);
    return entry.isDirectory() ? walk(entryPath) : [entryPath];
  });
}

describe('modal guard', () => {
  it('matches an antd Modal import', () => {
    assert.ok(antModalImport.test("import { Button, Modal } from 'antd';"));
    assert.ok(antModalImport.test("import { Modal as AntModal } from 'antd';"));
    assert.ok(!antModalImport.test("import { Modals } from 'antd';"));
    assert.ok(!antModalImport.test("import { LariModal as Modal } from '../LariModal';"));
  });

  it('keeps antd Modal out of the screens except the allowed files', () => {
    const offences = walk(sourceRoot)
      .filter((file) => /\.(tsx|ts)$/.test(file))
      .map((file) => path.relative(sourceRoot, file).split(path.sep).join('/'))
      .filter((relative) => !allowed.has(relative))
      .filter((relative) => antModalImport.test(fs.readFileSync(path.join(sourceRoot, relative), 'utf8')));
    assert.deepEqual(offences, []);
  });

  it('lists only files that still import antd Modal', () => {
    for (const relative of allowed.keys()) {
      const text = fs.readFileSync(path.join(sourceRoot, relative), 'utf8');
      assert.ok(antModalImport.test(text), `${relative} no longer imports antd Modal: drop it from the allow-list`);
    }
  });
});
