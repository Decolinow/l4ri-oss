import { createRequire } from 'node:module';

const require = createRequire(import.meta.url);
const ts = require('typescript');

const FORBIDDEN_INPUT_TYPES = new Set(['date', 'datetime-local']);

function literalText(node) {
  if (!node) return undefined;
  if (ts.isStringLiteral(node) || ts.isNoSubstitutionTemplateLiteral(node)) return node.text;
  if (ts.isJsxExpression(node) && node.expression) return literalText(node.expression);
  return undefined;
}

/**
 * Native form controls the design system replaces: `<select>`, `type="date"` and
 * `type="datetime-local"`. A hidden file input stays allowed. Returns one entry per offence.
 */
export function findNativeControls(source, fileName = 'file.tsx') {
  const sourceFile = ts.createSourceFile(fileName, source, ts.ScriptTarget.Latest, true, ts.ScriptKind.TSX);
  const offences = [];
  const report = (node, what) => {
    const { line } = sourceFile.getLineAndCharacterOfPosition(node.getStart(sourceFile));
    offences.push({ line: line + 1, what });
  };

  const visit = (node) => {
    if (ts.isJsxOpeningElement(node) || ts.isJsxSelfClosingElement(node)) {
      const tag = node.tagName.getText(sourceFile);
      if (tag === 'select') report(node, '<select>');
      if (tag === 'input' || tag === 'Input') {
        for (const attribute of node.attributes.properties) {
          if (ts.isJsxAttribute(attribute) && attribute.name.getText(sourceFile) === 'type') {
            const value = literalText(attribute.initializer);
            if (value && FORBIDDEN_INPUT_TYPES.has(value)) report(attribute, `type="${value}"`);
          }
        }
      }
    }
    if (ts.isCallExpression(node) && /(^|\.)createElement$/.test(node.expression.getText(sourceFile))) {
      const [first] = node.arguments;
      if (first && ts.isStringLiteral(first) && first.text === 'select') report(node, 'createElement("select")');
    }
    ts.forEachChild(node, visit);
  };
  visit(sourceFile);
  return offences;
}
