import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import ts from 'typescript';

const repositoryRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../../../../../../');
const sourceRoots = [
  path.join(repositoryRoot, 'frontend/packages/web/src'),
  path.join(repositoryRoot, 'frontend/apps/oss-web/src'),
  path.join(repositoryRoot, 'frontend/apps/gallery/src'),
];

function collectInlineStyles(sourceRoot, directory = sourceRoot, files = []) {
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    const filePath = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      collectInlineStyles(sourceRoot, filePath, files);
    } else if (entry.isFile() && filePath.endsWith('.tsx')) {
      const source = fs.readFileSync(filePath, 'utf8');
      const sourceFile = ts.createSourceFile(filePath, source, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX);
      const visit = (node) => {
        if (ts.isJsxAttribute(node) && node.name.getText(sourceFile) === 'style') {
          const position = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
          files.push(`${path.relative(sourceRoot, filePath)}:${position.line + 1}`);
        }
        ts.forEachChild(node, visit);
      };
      visit(sourceFile);
    }
  }
  return files;
}

test('all frontend source roots use classes instead of JSX style attributes', () => {
  const inlineStyles = sourceRoots.flatMap((sourceRoot) => {
    assert.ok(fs.existsSync(sourceRoot), `Frontend source root does not exist: ${sourceRoot}`);
    return collectInlineStyles(sourceRoot).map((file) => `${path.basename(path.dirname(sourceRoot))}/${file}`);
  });
  assert.deepEqual(inlineStyles, [], `Inline JSX styles found:\n${inlineStyles.join('\n')}`);
});
