// Regression test of the field audit: a module parameter or a frontend text input that looks constrained (by the
// patterns in scripts/audit-fields/field-patterns.json) must be declared with an explicit type, allowed values and a
// range, or carry a written justification in scripts/audit-fields/justifications/*.json.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  classifyDescriptor,
  classifyFrontend,
  countDefinitionSites,
  justifications,
  scanDescriptors,
  scanFrontend,
} from '../audit-fields/audit-fields.mjs';

const { parameters, parsed } = scanDescriptors();
const descriptors = parameters.map(classifyDescriptor);
const frontend = scanFrontend().map(classifyFrontend);

const describe = (items, render) => items.map(render).join('\n  ');

test('every module parameter definition in the sources is parsed', () => {
  assert.equal(parsed, countDefinitionSites(), 'the parser skipped a parameter definition; adjust audit-fields.mjs');
  assert.ok(descriptors.length > 250, 'unexpectedly few module parameters');
});

test('no constrained-looking module parameter is a plain string without a justification', () => {
  const open = descriptors.filter((parameter) => parameter.status === 'UNRESOLVED');
  assert.equal(
    open.length,
    0,
    `Declare a Type (bool, int, decimal, enum with AllowedValues, url, list), a range, a unit or a ValidationPattern, or justify the parameter in scripts/audit-fields/justifications/*.json:\n  ${describe(open, (p) => `${p.key} (${p.file}:${p.line}) flagged by ${p.reasons.join(', ')}`)}`,
  );
});

test('numeric parameters declare a lower bound, enums declare their choices, versions declare a format', () => {
  const problems = [];
  for (const p of descriptors) {
    if (p.secret) continue;
    if ((p.declaredType === 'Int' || p.declaredType === 'Decimal') && p.min === null) problems.push(`${p.key}: numeric without Min`);
    if (p.declaredType === 'Enum' && !p.allowedValues?.length && !p.optionsSource) problems.push(`${p.key}: Enum without AllowedValues or OptionsSource`);
    if (/(ApiVersion|GraphApiVersion|ApiRevision)$/.test(String(p.name)) && !p.validationPattern) problems.push(`${p.key}: version without ValidationPattern`);
    if (/Model(Id)?$/.test(String(p.name)) && !/Path$/.test(String(p.name)) && p.declaredType !== 'Enum' && !justifications.descriptors[p.key]) {
      problems.push(`${p.key}: model parameter that is not an Enum with a catalog or curated list`);
    }
  }
  assert.deepEqual(problems, []);
});

test('justifications name an existing, still plain-string parameter and give a reason', () => {
  const byKey = new Map(descriptors.map((p) => [p.key, p]));
  const problems = [];
  for (const [key, reason] of Object.entries(justifications.descriptors)) {
    const p = byKey.get(key);
    if (!p) problems.push(`${key}: no such parameter`);
    else if (p.status !== 'justified') problems.push(`${key}: no longer needs a justification (status ${p.status})`);
    if (typeof reason !== 'string' || reason.trim().length < 15) problems.push(`${key}: the reason is too short`);
  }
  assert.deepEqual(problems, []);
});

test('every frontend text input is classified', () => {
  assert.ok(frontend.length > 100, 'unexpectedly few text inputs');
  const open = frontend.filter((field) => field.status === 'UNRESOLVED');
  assert.equal(
    open.length,
    0,
    `Use a select, combo, number input or switch, or justify the input in scripts/audit-fields/justifications/*.json (key "file::identity"):\n  ${describe(open, (f) => `${f.key} (${f.file}:${f.line}) flagged by ${f.reasons.join(', ')}`)}`,
  );
});

test('frontend justifications name an existing flagged input and give a reason', () => {
  const byKey = new Map(frontend.map((field) => [field.key, field]));
  const problems = [];
  for (const [key, reason] of Object.entries(justifications.frontend)) {
    const field = byKey.get(key);
    if (!field) problems.push(`${key}: no such input`);
    else if (field.status !== 'justified') problems.push(`${key}: no longer needs a justification (status ${field.status})`);
    if (typeof reason !== 'string' || reason.trim().length < 15) problems.push(`${key}: the reason is too short`);
  }
  assert.deepEqual(problems, []);
});
