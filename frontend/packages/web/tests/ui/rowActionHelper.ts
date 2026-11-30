import { fireEvent, screen, waitFor, within } from '@testing-library/react';

const escapeRegExp = (value: string) => value.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

/** Matches a menu item by its text; an icon adds its own accessible name in front of it. */
export const menuItemName = (action: string) => new RegExp(`(^|\\s)${escapeRegExp(action)}$`);

/**
 * Runs a row action whether the table shows it as an inline button or inside the "More actions" menu (a destructive action
 * such as Delete always lives in the menu). `row` is the row label the actions were named with.
 */
export async function clickRowAction(action: string, row: string): Promise<void> {
  const inlineName = `${action} ${row}`;
  const moreName = `More actions for ${row}`;
  await waitFor(() => {
    if (!screen.queryByRole('button', { name: inlineName }) && !screen.queryByRole('button', { name: moreName })) {
      throw new Error(`No "${action}" action for ${row}`);
    }
  });
  const inline = screen.queryByRole('button', { name: inlineName });
  if (inline) {
    fireEvent.click(inline);
    return;
  }
  fireEvent.click(screen.getByRole('button', { name: moreName }));
  const menu = await screen.findByRole('menu');
  fireEvent.click(within(menu).getByRole('menuitem', { name: menuItemName(action) }));
}
