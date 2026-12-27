import { describe, expect, it } from 'vitest';
import {
  approvalSentence,
  describeToolArguments,
  humanizeKey,
  toolNameAsWords,
} from '../../../../dist/features/chat/approvalSummary.js';
import { formatToolAnnotation } from '../../../../dist/features/chat/toolAnnotation.js';

const IMAGE_CALL = JSON.stringify({
  characterVersionId: '0a1b2c3e-0000-4000-8000-0123456789ab',
  brandId: '0a1b2c3d-0000-4000-8000-123456789abc',
  aspectRatio: '4:5',
  prompt: 'Photorealistic portrait of a scientist reading a paper under warm morning light, shallow depth of field',
});

describe('approval summary', () => {
  it('reads keys as words', () => {
    expect(humanizeKey('aspectRatio')).toBe('Aspect ratio');
    expect(humanizeKey('max_tokens')).toBe('Max tokens');
    expect(toolNameAsWords('media_generate_image')).toBe('Media generate image');
  });

  it('lists ids in the rows but keeps them out of the sentence', () => {
    const described = describeToolArguments(IMAGE_CALL);
    expect(described.rows.map((row) => row.label)).toEqual(['Character version id', 'Brand id', 'Aspect ratio', 'Prompt']);
    expect(described.hidden).toBe(0);
    expect(described.summary).not.toMatch(/0a1b2c3e|brand id|character version/i);
  });

  it('builds a clause from the most telling arguments and quotes free text', () => {
    const described = describeToolArguments(IMAGE_CALL);
    expect(described.summary).toBe('aspect ratio 4:5, prompt “Photorealistic portrait of a scientist reading…”');
  });

  it('keeps long values whole and limits the rows', () => {
    const wide = Object.fromEntries(Array.from({ length: 33 }, (_, index) => [`field${index}`, `value ${index} ${'x'.repeat(900)}`]));
    const described = describeToolArguments(JSON.stringify(wide));
    expect(described.rows).toHaveLength(30);
    expect(described.rows.every((row) => row.value.length > 900)).toBe(true);
    expect(described.hidden).toBe(3);
  });

  it('shows nested objects and lists of objects as labelled rows', () => {
    const described = describeToolArguments(JSON.stringify({
      message: { subject: 'Hello', body: 'First line\nSecond line' },
      items: [{ sku: 'A-1', quantity: 2 }],
    }));
    expect(described.rows).toEqual([
      { label: 'Message › Subject', value: 'Hello' },
      { label: 'Message › Body', value: 'First line\nSecond line' },
      { label: 'Items › 1 › Sku', value: 'A-1' },
      { label: 'Items › 1 › Quantity', value: '2' },
    ]);
  });

  it('skips empty values and unreadable input', () => {
    expect(describeToolArguments('{"a":"","b":null,"c":{},"e":[]}').rows).toEqual([]);
    expect(describeToolArguments('not json')).toEqual({ rows: [], hidden: 0, summary: '' });
    expect(describeToolArguments('[1,2]').rows).toEqual([]);
    expect(describeToolArguments(undefined).rows).toEqual([]);
  });

  it('joins arrays of scalars and keeps booleans and numbers', () => {
    const described = describeToolArguments('{"tags":["a","b"],"dryRun":false,"count":3}');
    expect(described.rows).toEqual([
      { label: 'Tags', value: 'a, b' },
      { label: 'Dry run', value: 'false' },
      { label: 'Count', value: '3' },
    ]);
  });

  it('writes one sentence, preferring a label written for the call', () => {
    expect(approvalSentence({ toolLabel: 'Issue refund', summary: 'amount 5' })).toBe('Waiting for your approval of Issue refund with amount 5.');
    expect(approvalSentence({ toolLabel: 'Issue refund', summary: '' })).toBe('Waiting for your approval of Issue refund.');
    expect(approvalSentence({ toolLabel: 'Issue refund', annotation: 'Refund order 1042 for 5.00 USD.', summary: 'amount 5' }))
      .toBe('Waiting for your approval: Refund order 1042 for 5.00 USD.');
  });
});

describe('the device of a home call', () => {
  it('reads in words in the rows and in the sentence of the tool', () => {
    expect(describeToolArguments('{"entityId":"cover.garage_door","action":"open_cover"}').rows)
      .toEqual([{ label: 'Device', value: 'Garage door' }, { label: 'Action', value: 'Open cover' }]);
    expect(formatToolAnnotation('Acting on ${entityId}', '{"entityId":"cover.garage_door"}')).toBe('Acting on Garage door');
    expect(formatToolAnnotation('Reading ${fileName}', '{"fileName":"light.png"}')).toBe('Reading light.png');
  });
});
