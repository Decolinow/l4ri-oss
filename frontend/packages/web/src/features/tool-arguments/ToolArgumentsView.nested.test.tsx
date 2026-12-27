import React from 'react';
import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { ToolArgumentsView } from './ToolArgumentsView';

describe('nested arguments', () => {
  it('gives a nested group the full width and keeps a plain value beside its label', () => {
    render(<ToolArgumentsView arguments={{ channel: 'instagram', visualSpecJson: '{"slides":[{"textSlots":[{"key":"titulo","xPermille":74}]}]}' }} />);
    const nested = (label: string) => screen.getByText(label).parentElement?.classList.contains('lari-tool-args__field--nested');
    expect(nested('Visual spec')).toBe(true);
    expect(nested('Text slots')).toBe(true);
    expect(nested('Channel')).toBe(false);
    expect(nested('X permille')).toBe(false);
  });
});
