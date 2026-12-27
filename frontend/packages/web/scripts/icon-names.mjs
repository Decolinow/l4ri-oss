/**
 * Finds Ant Design icons that would be read aloud. `@ant-design/icons` renders `role="img"` with the icon's file name as
 * its label, so a button "New agent" is announced as "plus New agent" unless the icon is `aria-hidden`. Every icon
 * element therefore says which it is: decoration (`aria-hidden`) or information (its own `aria-label`).
 */
import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const ts = require('typescript');

const REGISTRY_ICON = /^lariIcons\.\w+$/;
const REGISTRY_CHOICE = /\?\s*lariIcons\.\w+\s*:\s*lariIcons\.\w+$/;

/** The local names that stand for an icon: imports of `@ant-design/icons` and constants aliasing them or the registry. */
function iconNames(sourceFile) {
  const names = new Set();
  for (const statement of sourceFile.statements) {
    if (!ts.isImportDeclaration(statement) || statement.moduleSpecifier.text !== '@ant-design/icons') continue;
    for (const element of statement.importClause?.namedBindings?.elements ?? []) names.add(element.name.text);
  }
  const visit = (node) => {
    if (ts.isVariableDeclaration(node) && ts.isIdentifier(node.name) && /^[A-Z]/.test(node.name.text) && node.initializer) {
      const initializer = node.initializer.getText(sourceFile);
      if (REGISTRY_ICON.test(initializer) || REGISTRY_CHOICE.test(initializer) || names.has(initializer)) {
        names.add(node.name.text);
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return names;
}

export function findUnnamedIcons(source, fileName = 'file.tsx') {
  const sourceFile = ts.createSourceFile(fileName, source, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX);
  const names = iconNames(sourceFile);
  const offences = [];
  const visit = (node) => {
    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      const tag = node.tagName.getText(sourceFile);
      const attributes = node.attributes.properties.map((property) => property.name?.getText(sourceFile));
      if ((names.has(tag) || REGISTRY_ICON.test(tag)) && !attributes.includes('aria-hidden') && !attributes.includes('aria-label')) {
        offences.push({ line: sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile)).line + 1, what: `<${tag}>` });
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return offences;
}
