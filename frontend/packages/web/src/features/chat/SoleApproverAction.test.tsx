import { render, screen, waitFor } from '@testing-library/react';
import { describe, expect, it, vi } from 'vitest';
import { authContextObject } from '../../app/authContextObject';
import { SoleApproverAction } from './SoleApproverAction';

const draw = (eligible: boolean) => {
  const apiFetch = vi.fn(async () => new Response(JSON.stringify({ canSelfApproveWithCode: eligible })));
  render(
    <authContextObject.Provider value={{ apiFetch } as never}>
      <SoleApproverAction approval={{ toolName: 'open_garage' }} disabled={false} onApprove={vi.fn()} />
    </authContextObject.Provider>,
  );
  return apiFetch;
};

describe('SoleApproverAction', () => {
  it('offers the code only when the server says nobody else can approve', async () => {
    draw(true);
    expect(await screen.findByRole('button', { name: 'Approve with code' })).toBeTruthy();
  });

  it('shows nothing otherwise', async () => {
    const apiFetch = draw(false);
    await waitFor(() => expect(apiFetch).toHaveBeenCalled());
    expect(screen.queryByRole('button')).toBeNull();
  });
});
