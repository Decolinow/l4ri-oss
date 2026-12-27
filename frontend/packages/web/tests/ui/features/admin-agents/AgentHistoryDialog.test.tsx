import React from 'react';
import { cleanup, render, screen } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { AgentHistoryDialog } from '../../../../dist/features/admin-agents/AgentHistoryDialog.js';

const requestJson = vi.fn();
vi.mock('../../../../dist/hooks/useApiRequest.js', () => ({ useApiRequest: () => requestJson }));
vi.mock('../../../../dist/design-system/hooks/index.js', () => ({ useLariConfirm: () => ({ confirm: vi.fn() }) }));
vi.mock('../../../../dist/features/admin/useTenantUserOptions.js', () => ({ useTenantUserOptions: () => [] }));

const version = (id: string, changedFields: string[]) => ({ versionId: id, savedAt: '2026-12-20T10:00:00Z', savedBy: 'ana', isCurrent: id === 'v2', changedFields });

describe('AgentHistoryDialog', () => {
  afterEach(() => { cleanup(); requestJson.mockReset(); });

  it('says who created the first version and who saved the later ones', async () => {
    requestJson.mockResolvedValue([version('v2', ['name']), version('v1', [])]);
    render(<AgentHistoryDialog agent={{ id: 'a1', name: 'Writer' } as never} onClose={vi.fn()} onRestored={vi.fn()} />);
    expect(await screen.findByText(/Created by/)).toBeInTheDocument();
    expect(screen.getByText(/Saved by/)).toHaveTextContent('Name');
  });
});
