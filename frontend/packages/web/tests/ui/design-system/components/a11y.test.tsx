import { expect, test } from 'vitest';
import React from 'react';
import { render } from '@testing-library/react';
import axe from 'axe-core';
import { LariChatMessage } from '../../../../dist/features/chat/LariChatMessage.js';
import { LariPageHeader } from '../../../../dist/design-system/layouts/LariPageHeader.js';
import { LariModal } from '../../../../dist/design-system/components/LariModal.js';

async function expectNoAccessibilityViolations(element: HTMLElement) {
  // jsdom has no canvas implementation, so axe cannot evaluate color
  // contrast here. Contrast remains part of the browser/manual QA gate.
  const results = await axe.run(element, {
    rules: { 'color-contrast': { enabled: false } },
  });
  expect(results.violations).toEqual([]);
}

test('admin modal fixture has no axe violations', async () => {
  const { baseElement } = render(
    <LariModal title="Edit settings" onClose={() => undefined}>
      <label>
        Name
        <input aria-label="Name" />
      </label>
      <button type="button">Save</button>
    </LariModal>
  );

  await expectNoAccessibilityViolations(baseElement);
});

test('vertical page header fixture has no axe violations', async () => {
  const { baseElement } = render(
    <main aria-label="Billing workspace">
      <LariPageHeader
        eyebrow="Billing"
        title="Companies"
        subtitle="Manage the tenant company workspace."
        status="Ready"
        extra={<button type="button">Add company</button>}
      />
    </main>
  );

  await expectNoAccessibilityViolations(baseElement);
});

test('chat message fixture has no axe violations', async () => {
  const { baseElement } = render(
    <main aria-label="Chat conversation">
      <LariChatMessage role="assistant" avatar={<span>AI</span>}>
        <h2>Assistant response</h2>
        <p>Your request is ready.</p>
      </LariChatMessage>
    </main>
  );

  await expectNoAccessibilityViolations(baseElement);
});

test('error states for every cause have no axe violations', async () => {
  const { LariErrorState } = await import('../../../../dist/design-system/components/LariErrorState.js');
  const { baseElement } = render(
    <main aria-label="States">
      {(['module-disabled', 'permission-denied', 'not-found', 'unavailable', 'unknown'] as const).map((cause) => (
        <LariErrorState key={cause} cause={cause} variant="panel" retry={() => undefined} detail="GET /api/x" traceId="t-1" />
      ))}
    </main>
  );

  await expectNoAccessibilityViolations(baseElement);
});
