import { fireEvent, render, screen } from '@testing-library/react';
import { LariDataTable } from './LariDataTable';

const items = [
  { id: '1', name: 'Writer', module: 'Marketing' },
  { id: '2', name: 'Editor', module: 'Marketing' },
  { id: '3', name: 'Collector', module: 'Finance' },
];

const list = () => render(
  <LariDataTable
    items={items}
    getKey={(item) => item.id}
    aria-label="Agents"
    layout="rows"
    groupBy={{ get: (item) => item.module, label: (key) => key, collapsible: true }}
    columns={[{ header: 'Name', render: (item) => item.name }]}
  />,
);

describe('LariDataTable collapsible groups', () => {
  it('closes and reopens the rows of one group and keeps its count', () => {
    list();
    const marketing = screen.getByRole('button', { name: /Marketing 2/ });
    expect(marketing).toHaveAttribute('aria-expanded', 'true');
    fireEvent.click(marketing);
    expect(marketing).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByText('Writer')).not.toBeInTheDocument();
    expect(screen.getByText('Collector')).toBeInTheDocument();
    fireEvent.click(marketing);
    expect(screen.getByText('Writer')).toBeInTheDocument();
  });
});
