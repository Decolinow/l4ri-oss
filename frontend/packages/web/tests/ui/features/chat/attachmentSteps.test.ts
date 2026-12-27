import { describe, expect, it } from 'vitest';
import { numberAttachmentSteps } from '../../../../src/features/chat/toolAnnotation';

describe('several reads of attachments', () => {
  it('says which one each step is, and leaves other steps alone', () => {
    expect(numberAttachmentSteps('Reading the attached file', 2, 4)).toBe('Reading attached file 2 of 4');
    expect(numberAttachmentSteps('Reading the attached file', 1, 1)).toBe('Reading the attached file');
    expect(numberAttachmentSteps('Searching memories', 1, 3)).toBe('Searching memories');
  });
});
