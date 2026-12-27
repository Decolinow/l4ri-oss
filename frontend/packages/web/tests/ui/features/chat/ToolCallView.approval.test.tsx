import React from 'react';
import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { ToolCallView } from '../../../../dist/features/chat/ToolCallView.js';
import { FrontendHostProvider } from '../../../../dist/app/frontend/frontendHostContext.js';

const EXPOSED = 'api_issue_refund_01a2144487f9';

const pendingTool = (overrides: Record<string, unknown> = {}) => ({
  id: 'call-1',
  toolName: EXPOSED,
  arguments: '{}',
  sequence: 1,
  status: 'pending_approval' as const,
  ...overrides,
});

describe('ToolCallView approval card', () => {
  it('names the tool the way a person knows it and keeps the exposed id out of the header', () => {
    const { container } = render(<ToolCallView tool={pendingTool()} onApprove={vi.fn()} />);
    const header = container.querySelector('.lari-expandable-card__header') as HTMLElement;
    expect(within(header).getByText('Issue refund')).toBeInTheDocument();
    expect(header.textContent).not.toContain(EXPOSED);
  });

  it('offers the exposed id as a copy chip in the details', () => {
    render(<ToolCallView tool={pendingTool()} onApprove={vi.fn()} />);
    expect(screen.getByText(EXPOSED)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Copy tool id' })).toBeInTheDocument();
  });

  it('says "No parameters" in words instead of showing an empty object', () => {
    const { container } = render(<ToolCallView tool={pendingTool({ arguments: '{}' })} onApprove={vi.fn()} />);
    expect(screen.getByText('No parameters')).toBeInTheDocument();
    expect(container.querySelector('pre')).toBeNull();
    expect(screen.queryByText('{}')).toBeNull();
  });

  it('still shows real parameters in a code block', () => {
    const { container } = render(<ToolCallView tool={pendingTool({ arguments: '{"amount":5}' })} onApprove={vi.fn()} />);
    expect(container.querySelector('pre')?.textContent).toContain('"amount"');
    expect(screen.queryByText('No parameters')).toBeNull();
  });

  it('uses Approve and Deny, Deny first, and never the old Authorize/Decline wording', () => {
    render(<ToolCallView tool={pendingTool()} onApprove={vi.fn()} />);
    const buttons = screen.getAllByRole('button').map((button) => button.textContent);
    expect(buttons.indexOf('Deny')).toBeGreaterThan(-1);
    expect(buttons.indexOf('Deny')).toBeLessThan(buttons.indexOf('Approve'));
    expect(screen.queryByText(/Authorize|Decline/)).toBeNull();
  });

  it('keeps a built-in tool name as its own header and adds no id row', () => {
    const { container } = render(<ToolCallView tool={pendingTool({ toolName: 'generate_guid' })} onApprove={vi.fn()} />);
    expect(container.querySelector('.tool-card__id')).toBeNull();
    fireEvent.click(screen.getByRole('button', { name: 'Approve' }));
  });
  describe('the sentence and the arguments of a paused call', () => {
    const call = (overrides: Record<string, unknown> = {}) => pendingTool({
      toolName: 'media_generate_image',
      arguments: JSON.stringify({ brandId: '0a1b2c3d-0000-4000-8000-123456789abc', aspectRatio: '4:5', prompt: 'A scientist at dawn' }),
      ...overrides,
    });

    it('says what is waiting in one sentence instead of the old generic line', () => {
      render(<ToolCallView tool={call()} onApprove={vi.fn()} />);
      expect(screen.getByText('Waiting for your approval of Media generate image with aspect ratio 4:5, prompt “A scientist at dawn”.')).toBeInTheDocument();
      expect(screen.queryByText(/needs your confirmation/)).toBeNull();
      expect(screen.getByText('Nothing runs until you decide.')).toBeInTheDocument();
    });

    it('uses the label the server rendered for this call when there is one', () => {
      render(<ToolCallView tool={call({ annotationText: 'Generate an image for Acme Blog' })} onApprove={vi.fn()} />);
      expect(screen.getByText('Waiting for your approval: Generate an image for Acme Blog.')).toBeInTheDocument();
    });

    it('shows every argument as a labelled row and keeps the raw JSON under Technical details', () => {
      const { container } = render(<ToolCallView tool={call()} onApprove={vi.fn()} />);
      const rows = container.querySelectorAll('.lari-tool-args__field');
      expect(Array.from(rows).map((row) => row.querySelector('dt')?.textContent)).toEqual(['Aspect ratio', 'Prompt', 'Brand id']); // an id with no name goes last, under Identifiers
      expect(screen.getByText('0a1b2c3d-0000-4000-8000-123456789abc')).toBeInTheDocument();
      const details = Array.from(container.querySelectorAll('details.lari-technical-details'))
        .find((element) => element.querySelector('summary')?.textContent === 'Technical details') as HTMLDetailsElement;
      expect(details.open).toBe(false);
      expect(details.querySelector('summary')?.textContent).toBe('Technical details');
      expect(details.querySelector('pre')?.textContent).toContain('brandId');
    });

    it('leaves a call that is not waiting for approval as it was: a plain Parameters block', () => {
      const { container } = render(<ToolCallView tool={call({ status: 'completed' })} defaultOpen />);
      expect(container.querySelector('.approval-arguments')).toBeNull();
      expect(container.querySelector('details.lari-technical-details')).toBeNull();
      expect(container.querySelector('pre')?.textContent).toContain('aspectRatio');
    });

    it('asks for a reload when an accepted decision brings no progress, instead of recording forever', async () => {
      vi.useFakeTimers();
      try {
        render(<ToolCallView tool={call()} onApprove={vi.fn(async () => undefined)} />);
        await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Approve' })); });
        act(() => { vi.advanceTimersByTime(30_000); });
        expect(screen.getByText('Your decision was recorded, but no progress has arrived. Reload the page to see where it stands.')).toBeInTheDocument();
      } finally {
        vi.useRealTimers();
      }
    });

    it('swaps the sentence for the progress line while the decision is recorded', async () => {
      const onApprove = vi.fn(() => new Promise<void>(() => undefined));
      render(<ToolCallView tool={call()} onApprove={onApprove} />);
      fireEvent.click(screen.getByRole('button', { name: 'Approve' }));
      expect(await screen.findByText('Recording your decision and continuing…')).toBeInTheDocument();
      expect(screen.queryByText(/Waiting for your approval/)).toBeNull();
    });
  });
});

describe('ToolCallView approval card with a host that names arguments', () => {
  const BRAND = '01a21444-87f9-7abc-8def-0123456789ab';
  const OTHER = '01a21444-87f9-7abc-8def-0123456789ac';

  const renderWith = (nameApprovalArgument: (argument: { toolName: string; key: string; value: string }) => string | undefined) => render(
    <FrontendHostProvider value={{
      path: '/chat',
      context: { tenantId: null, roles: [], permissions: [], enabledBackendModules: [] },
      chat: { nameApprovalArgument },
    }}>
      <ToolCallView tool={pendingTool({ arguments: JSON.stringify({ brandId: BRAND, audienceIds: [BRAND, OTHER] }) })} onApprove={vi.fn()} />
    </FrontendHostProvider>,
  );

  it('shows the names in the rows and the sentence, and keeps what the host does not know', () => {
    const nameArgument = vi.fn(({ value }: { value: string }) => (value === BRAND ? 'Acme' : undefined));
    const { container } = renderWith(nameArgument);

    const rows = container.querySelector('.lari-tool-args__fields') as HTMLElement;
    expect(within(rows).getAllByText('Acme')).toHaveLength(2);
    expect(within(rows).getByText(OTHER)).toBeInTheDocument();
    expect(container.querySelector('.approval__sentence')?.textContent).toContain('brand id Acme');
    expect(nameArgument).toHaveBeenCalledWith({ toolName: EXPOSED, key: 'audienceIds', value: OTHER });
  });

  it('shows the values as they are when the host function throws', () => {
    const { container } = renderWith(() => { throw new Error('not ready'); });

    expect(within(container.querySelector('.lari-tool-args__fields') as HTMLElement).getAllByText(BRAND).length).toBeGreaterThan(0);
  });
});

describe('ToolCallView double click', () => {
  it('sends one decision for two clicks in the same go', () => {
    const onApprove = vi.fn(() => new Promise<void>(() => {}));
    render(<ToolCallView tool={pendingTool()} onApprove={onApprove} />);
    const approve = screen.getByRole('button', { name: 'Approve' });
    act(() => {
      approve.click();
      approve.click();
    });
    expect(onApprove).toHaveBeenCalledTimes(1);
  });
});
