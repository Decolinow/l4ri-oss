import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { describe, it } from 'node:test';
import { readAppStyles } from '../../appStyles.mjs';

const css = readAppStyles('src').replace(/\/\*[\s\S]*?\*\//g, '');

/** Every `selector { body }` of the sheet, with the media condition around it (empty outside one). */
const rules = () => {
  const found = [];
  const open = [];
  let text = '';
  for (const character of css) {
    if (character === '{') {
      open.push(text.trim());
      text = '';
    } else if (character === '}') {
      const selector = open.pop();
      if (selector && !selector.startsWith('@')) {
        const media = open.filter((entry) => entry.startsWith('@media')).join(' ');
        for (const single of selector.split(',')) found.push({ selector: single.trim(), media, body: text });
      }
      text = '';
    } else {
      text += character;
    }
  }
  return found;
};

describe('chat styles', () => {
  it('leaves the picked agent invisible while a search is typed over it', () => {
    const painting = rules().filter((rule) => rule.selector.includes('.chat-agent-picker')
      && rule.selector.includes('.ant-select-content')
      && /(^|[;\s])color\s*:/.test(rule.body));

    assert.ok(painting.length > 0);
    for (const rule of painting) assert.match(rule.selector, /:not\(\.ant-select-content-has-search-value\)/);
  });

  it('never squeezes Deny and Approve under their own width', () => {
    const columns = rules().filter((rule) => rule.selector === '.approval__actions' && /grid-template-columns/.test(rule.body));

    assert.ok(columns.length > 0);
    for (const rule of columns) assert.match(rule.body, /auto-fit,\s*minmax\(min\(88px,\s*100%\)/);
  });

  it('gives an activity title its own line on a phone', () => {
    const wraps = rules().some((rule) => rule.media.includes('max-width: 576px')
      && rule.selector === '.action-group .lari-expandable-card__header'
      && /flex-wrap\s*:\s*wrap/.test(rule.body));

    assert.ok(wraps);
  });
});
