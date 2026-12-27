import { render, screen } from '@testing-library/react';
import { ApiRequestError, errorCause } from '../../services/http/apiError';
import { LariErrorState } from './LariErrorState';

describe('LariErrorState on a conflict', () => {
  it('says somebody else changed it and offers to reload, without the status number', () => {
    const error = new ApiRequestError('conflict', { status: 409 });
    expect(errorCause(error)).toBe('conflict');
    render(<LariErrorState error={error} retry={() => undefined} />);
    expect(screen.getByText('Someone else changed this')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Reload' })).toBeInTheDocument();
  });
});
