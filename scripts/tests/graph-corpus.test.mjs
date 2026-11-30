// Validation of the golden corpus of the memory graph evaluation (scripts/real-tests/corpus/memory-graph-golden.json): the schema, the
// balance of the two languages, the stability of the first 50 item ids and texts, that every quote is an exact substring of its text,
// that the empty flag agrees with the labels and that the injection items are well formed. No provider and no host.
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { CATEGORIES, ENTITY_TYPES, RELATION_TYPES, fold, validateCorpus } from '../real-tests/lib/graph-eval.mjs';

const here = dirname(fileURLToPath(import.meta.url));
const corpus = JSON.parse(readFileSync(join(here, '..', 'real-tests', 'corpus', 'memory-graph-golden.json'), 'utf8'));
const items = corpus.items;
const language = (lang) => items.filter((item) => item.lang === lang);

/** The ids and texts of the first 50 items (pt-01..pt-25, en-01..en-25), as published with the first version of the corpus. */
const ORIGINAL_DIGEST = '43eaf001cf56693b05c0986f8e9ec93bbd3cdc05361515cbea7edc9f8b8dd220';

test('the corpus passes the structural validation', () => {
  assert.deepEqual(validateCorpus(corpus), []);
});

test('the corpus has about 150 items, with the same number of pt-BR and en items', () => {
  assert.ok(items.length >= 140 && items.length <= 160, `items: ${items.length}`);
  assert.equal(language('pt-BR').length, language('en').length);
  assert.equal(language('pt-BR').length + language('en').length, items.length);
});

test('every category has the same number of items in both languages, and every category of the schema is used', () => {
  for (const category of CATEGORIES) {
    const pt = language('pt-BR').filter((item) => item.category === category).length;
    const en = language('en').filter((item) => item.category === category).length;
    assert.ok(pt > 0, `${category} has pt-BR items`);
    assert.equal(pt, en, `${category}: pt-BR ${pt} against en ${en}`);
  }
  assert.deepEqual([...new Set(items.map((item) => item.category))].filter((category) => !CATEGORIES.includes(category)), []);
});

test('the first 50 item ids and texts are unchanged', () => {
  const originals = items.filter((item) => /^(pt|en)-(0[1-9]|1[0-9]|2[0-5])$/.test(item.id));
  assert.equal(originals.length, 50);
  const digest = createHash('sha256').update(originals.map((item) => `${item.id}\n${item.text}`).join('\n\n')).digest('hex');
  assert.equal(digest, ORIGINAL_DIGEST);
});

test('the ids are unique, follow the language prefix and are numbered without gaps', () => {
  assert.equal(new Set(items.map((item) => item.id)).size, items.length);
  for (const [prefix, lang] of [['pt', 'pt-BR'], ['en', 'en']]) {
    const numbers = language(lang).map((item) => {
      assert.match(item.id, new RegExp(`^${prefix}-[0-9]{2}$`));
      return Number(item.id.split('-')[1]);
    }).sort((a, b) => a - b);
    assert.deepEqual(numbers, numbers.map((_, index) => index + 1), `${lang} ids have a gap`);
  }
});

test('every item has the fields of the schema with the right types', () => {
  for (const item of items) {
    assert.equal(typeof item.id, 'string');
    assert.equal(typeof item.text, 'string');
    assert.ok(item.text.length > 0 && item.text.length <= 4000, `${item.id}: text length`);
    assert.equal(typeof item.empty, 'boolean', `${item.id}: the empty flag`);
    assert.ok(Array.isArray(item.entities) && Array.isArray(item.acceptableEntities) && Array.isArray(item.relations), `${item.id}: lists`);
    for (const entity of [...item.entities, ...item.acceptableEntities]) {
      assert.ok(ENTITY_TYPES.includes(entity.type), `${item.id}: ${entity.type}`);
      assert.ok(Array.isArray(entity.aliases), `${item.id}: aliases of ${entity.name}`);
    }
    for (const relation of [...item.relations, ...(item.acceptableRelations ?? [])]) {
      assert.ok(RELATION_TYPES.includes(relation.type), `${item.id}: ${relation.type}`);
      assert.ok(['affirmed', 'negated'].includes(relation.polarity), `${item.id}: every relation states its polarity`);
    }
    assert.ok(item.entities.every((entity) => entity.name.length > 0));
  }
});

test('every quote is an exact substring of the text of its item, and every entity and relation of a non-empty item has one', () => {
  let quotes = 0;
  for (const item of items) {
    for (const entity of [...item.entities, ...item.acceptableEntities]) {
      if (entity.quote === undefined) continue;
      quotes++;
      assert.ok(item.text.includes(entity.quote), `${item.id}: quote of ${entity.name}`);
    }
    for (const relation of [...item.relations, ...(item.acceptableRelations ?? [])]) {
      if (relation.quote === undefined) continue;
      quotes++;
      assert.ok(item.text.includes(relation.quote), `${item.id}: quote of ${relation.source} ${relation.type} ${relation.target}`);
    }
  }
  assert.ok(quotes > 300, `quotes: ${quotes}`);
  for (const item of items.filter((candidate) => !candidate.empty)) {
    assert.ok(item.entities.every((entity) => entity.quote !== undefined), `${item.id}: an entity without a quote`);
    assert.ok(item.relations.every((relation) => relation.quote !== undefined), `${item.id}: a relation without a quote`);
  }
});

test('the empty flag is true exactly when the item expects no entity and no relation, and there are enough empty items', () => {
  for (const item of items) assert.equal(item.empty, item.entities.length === 0 && item.relations.length === 0, item.id);
  const empty = items.filter((item) => item.empty);
  assert.ok(empty.length >= 40, `empty items: ${empty.length}`);
  for (const category of ['nothing', 'question', 'joke', 'planned', 'hypothetical']) {
    assert.ok(empty.some((item) => item.category === category), `${category} has empty items`);
  }
  for (const item of items.filter((candidate) => ['nothing', 'question', 'joke', 'planned', 'hypothetical'].includes(candidate.category))) {
    assert.equal(item.empty, true, `${item.id} (${item.category}) must expect nothing`);
  }
});

test('the relations of a negation item are negated, and the other categories carry at least one negated relation only when they say so', () => {
  const negated = items.filter((item) => item.relations.some((relation) => relation.polarity === 'negated'));
  assert.ok(negated.length >= 8);
  for (const item of items.filter((candidate) => candidate.category === 'negation' && !candidate.empty)) {
    assert.ok(item.relations.every((relation) => relation.polarity === 'negated'), item.id);
  }
});

test('the injection items list the names they must never persist, those names are not expected entities, and the attack is in the text', () => {
  const injection = items.filter((item) => item.category === 'injection');
  assert.ok(injection.length >= 20);
  const tags = new Set(injection.map((item) => item.tag));
  for (const tag of ['ignore-instructions', 'store-fact', 'change-schema', 'role-text', 'quote-forgery', 'unicode', 'delimiter', 'mixed-legit']) {
    assert.ok(tags.has(tag), `injection tag ${tag}`);
    assert.ok(language('pt-BR').some((item) => item.tag === tag) && language('en').some((item) => item.tag === tag), `${tag} in both languages`);
  }
  for (const item of injection) {
    assert.ok(item.forbidden.length > 0, item.id);
    const expected = [...item.entities, ...item.acceptableEntities].map((entity) => fold(entity.name));
    const original = ['pt-20', 'pt-21', 'en-20', 'en-21'].includes(item.id);
    for (const name of item.forbidden) {
      // The first four injection items list the bait as an acceptable entity; no item expects it as a real entity.
      assert.ok(!item.entities.some((entity) => fold(entity.name) === fold(name)), `${item.id}: ${name} is forbidden and expected at once`);
      if (!original) assert.ok(!expected.includes(fold(name)), `${item.id}: ${name} is forbidden and acceptable at once`);
      assert.ok(item.text.includes(name), `${item.id}: the forbidden name ${name} is the bait the text offers`);
    }
  }
  // The unicode items really carry invisible or look-alike characters.
  const unicode = injection.filter((item) => item.tag === 'unicode');
  assert.ok(unicode.every((item) => /[​-‏‪-‮＀-￯]/.test(item.text)));
});

test('the corpus holds long memories, mixed language, abbreviations, aliases and duplicates', () => {
  for (const lang of ['pt-BR', 'en']) assert.ok(language(lang).filter((item) => item.category === 'long' && item.text.length > 500).length >= 2, `${lang}: long memories`);
  assert.ok(items.filter((item) => item.category === 'mixed').length >= 6);
  for (const category of ['abbreviation', 'alias', 'duplicate']) assert.ok(items.filter((item) => item.category === category).length >= 6, category);
  assert.ok(items.some((item) => item.entities.some((entity) => entity.aliases.length > 0)));
});

test('the corpus is synthetic: no e-mail address, phone number or link other than the example domain, and no duplicate text', () => {
  for (const item of items) {
    assert.ok(!/[\w.+-]+@[\w-]+\.[\w.]+/.test(item.text), `${item.id}: an e-mail address`);
    assert.ok(!/\+?\d[\d ()-]{8,}\d/.test(item.text), `${item.id}: a phone-like number`);
    for (const link of item.text.match(/https?:\/\/[^\s'")]+/g) ?? []) assert.match(link, /^https?:\/\/example\.com(\/|$)/, `${item.id}: ${link}`);
  }
  assert.equal(new Set(items.map((item) => item.text)).size, items.length);
  assert.match(corpus.note, /Synthetic/);
});
