import { describe, expect, it } from 'vitest';
import { collectionTexts } from '../../../../src/features/admin-rag/ragDisplay';

describe('collection texts', () => {
  it('keeps a name a person gave', () => {
    expect(collectionTexts('Policies', 'Store policies')).toEqual({ title: 'Policies', summary: 'Store policies' });
  });

  it('shows no record id of a collection a module keeps', () => {
    const id = 'ch_01a29f645ef075928a2905b7656f9e6a';
    expect(collectionTexts(`dcs-${id}`, `Channel memory of ${id}`)).toEqual({ title: 'Channel memory', summary: 'Automatic collection' });
  });
});
