import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { PromptTimeWarning, usesVolatileTime } from '../../src/features/admin/PromptTimeWarning';

describe('time placeholders in a system prompt', () => {
  it.each(['Now: ${{time}}', 'Now: ${{ utcNow }}', '${{UTCNOW}}'])('flags %s', (prompt) => {
    expect(usesVolatileTime(prompt)).toBe(true);
  });

  it.each(['Today is ${{date}}', 'Hour ${{timeHour}}', 'What time is it?', ''])('accepts %s', (prompt) => {
    expect(usesVolatileTime(prompt)).toBe(false);
  });

  it('warns with the stable alternatives', () => {
    render(<PromptTimeWarning prompt="${{time}}" />);
    expect(screen.getByRole('alert').textContent).toContain('${{timeHour}}');
  });

  it('shows nothing for a stable prompt', () => {
    render(<PromptTimeWarning prompt="${{date}}" />);
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
