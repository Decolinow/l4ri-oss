import assert from 'node:assert/strict';
import { describe, it } from 'node:test';
import { localizeRunStop } from '../../../dist/utils/runStopMessage.js';

describe('localizeRunStop', () => {
  it('words the stops of the runtime and leaves any other line alone', () => {
    assert.equal(localizeRunStop('Run exceeded its maximum execution duration.'), 'The run took longer than allowed.');
    assert.equal(localizeRunStop('Run stopped: tool call limit (5) reached.'), 'Run stopped: the limit of 5 tool calls was reached.');
    assert.equal(localizeRunStop('Something else.'), undefined);
  });
});
