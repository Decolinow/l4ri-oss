import { expect, test } from 'vitest';
import { useState } from 'react';
import { fireEvent, render, screen } from '@testing-library/react';
import { LariRepeatableFieldList } from '../../../../dist/design-system/components/LariRepeatableFieldList.js';

interface HeaderRow {
  key: string;
  value: string;
}

function HeadersHarness() {
  const [headers, setHeaders] = useState<HeaderRow[]>([{ key: 'X-Correlation-Id', value: '' }]);
  return (
    <LariRepeatableFieldList
      items={headers}
      onChange={setHeaders}
      createItem={() => ({ key: '', value: '' })}
      addLabel="Header"
      renderItem={(item, index, update) => (
        <span key="fields">
          <input aria-label={`Header ${index} key`} value={item.key} onChange={(e) => update({ key: e.target.value })} />
          <input aria-label={`Header ${index} value`} value={item.value} onChange={(e) => update({ value: e.target.value })} />
        </span>
      )}
    />
  );
}

test('adds, edits, and removes rows', () => {
  render(<HeadersHarness />);

  expect(screen.getByLabelText('Header 0 key')).toHaveValue('X-Correlation-Id');

  fireEvent.click(screen.getByRole('button', { name: 'Header' }));
  expect(screen.getByLabelText('Header 1 key')).toBeInTheDocument();

  fireEvent.change(screen.getByLabelText('Header 1 key'), { target: { value: 'X-Tenant-Id' } });
  expect(screen.getByLabelText('Header 1 key')).toHaveValue('X-Tenant-Id');

  fireEvent.click(screen.getAllByRole('button', { name: 'Remove' })[0]);
  expect(screen.queryByLabelText('Header 0 key')).toHaveValue('X-Tenant-Id');
  expect(screen.queryByLabelText('Header 1 key')).not.toBeInTheDocument();
});
