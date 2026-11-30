// The Agent Runs screens at the width the owner works at (a 1440 px window, sidebar open): both tables (the user view at /runs and the administrator
// view at /admin/runs, which has the extra User column) fit without a horizontal scroll, the Cost cell is inside the window and is not hidden behind the
// sticky actions column, and a state ("Completed") never breaks over two lines, in the table and in the State filter. Regression tests for the screenshot
// gallery work (the Cost column was clipped, the selected state tag broke into "Complete / d"). The unit tests of the widths are in
// frontend/packages/web/tests/ui/features/trace/RunHistoryPage.test.tsx; these measure the real page.
import { chooseOption, openPath, settle } from '../lib/ui.mjs';

export const suite = 'runs';

const VIEWPORT = { width: 1440, height: 900 };

/** Measures the first rows of the run table: where the Cost cell sits against the window and the actions cell, whether the table scrolls sideways and whether the state text stays on one line. */
const measureTable = (page) => page.evaluate(() => {
  const table = document.querySelector('[data-testid="run-history-table"] table') ?? document.querySelector('.ant-table table');
  if (!table) return { error: 'no table' };
  const headers = [...table.querySelectorAll('thead th')].map((th) => (th.innerText || '').trim());
  const cost = headers.indexOf('Cost');
  const state = headers.indexOf('State');
  const rows = [...table.querySelectorAll('tbody tr.ant-table-row')].slice(0, 8);
  const lines = (cell) => {
    const range = document.createRange();
    const walker = document.createTreeWalker(cell, NodeFilter.SHOW_TEXT);
    let counts = [];
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.textContent.trim()) continue;
      range.selectNodeContents(node);
      counts.push({ text: node.textContent.trim(), lines: new Set([...range.getClientRects()].map((rect) => Math.round(rect.top))).size });
    }
    return counts;
  };
  const scroller = table.closest('.ant-table-content, .ant-table-body') ?? table.parentElement;
  return {
    headers, cost, state,
    viewportWidth: document.documentElement.clientWidth,
    pageScrollsSideways: document.documentElement.scrollWidth > document.documentElement.clientWidth,
    tableScrollsSideways: scroller ? scroller.scrollWidth > scroller.clientWidth + 1 : false,
    scroller: scroller ? { cls: scroller.className, scrollWidth: scroller.scrollWidth, clientWidth: scroller.clientWidth, tableWidth: table.getBoundingClientRect().width } : null,
    rows: rows.map((row) => {
      const cells = [...row.querySelectorAll('td')];
      const rect = (cells[cost] ?? row).getBoundingClientRect();
      const actions = cells[cells.length - 1].getBoundingClientRect();
      return { cost: (cells[cost]?.innerText || '').trim(), costLeft: rect.left, costRight: rect.right, actionsLeft: actions.left, actionsRight: actions.right, actionButtons: [...cells[cells.length - 1].querySelectorAll('button')].map((b) => { const r = b.getBoundingClientRect(); return { left: r.left, right: r.right }; }), stateLines: state >= 0 ? lines(cells[state]) : [] };
    })
  };
});

export const scenarios = [
  {
    id: 'ui.runs.table-fits-1440',
    title: 'Agent Runs in a 1440 px window: the page does not scroll sideways (the table container by 18 px is a reported defect), the Cost cell is inside the window and left of the actions column, and the state never wraps (user and administrator views)',
    routes: ['/runs', '/admin/runs'],
    async run(t) {
      const session = await t.open({ viewport: VIEWPORT });
      const { page } = session;
      for (const path of ['/runs', '/admin/runs']) {
        await openPath(session, path);
        await page.getByRole('region', { name: 'Runs' }).waitFor({ state: 'visible', timeout: 15_000 }).catch(() => {});
        await settle(page);
        const measured = await measureTable(page);
        if (measured.error || measured.rows.length === 0) { t.skipCheck(`${path} shows runs`, measured.error ?? 'the stack has no run in the list: run any scenario with a chat first'); continue; }
        t.check(`${path}: the table has the Cost and State columns`, measured.cost >= 0 && measured.state >= 0, measured.headers);
        t.check(`${path}: the page does not scroll sideways at 1440 px`, !measured.pageScrollsSideways, measured.scroller);
        // The row actions (icon-only "View trace" and the menu) fit the sticky actions column: the table container does not scroll sideways (it did, by 18 px).
        t.check(`${path}: the table container does not scroll sideways at 1440 px`, !measured.tableScrollsSideways, JSON.stringify(measured.scroller));
        for (const [index, row] of measured.rows.entries()) {
          t.check(`${path}: row ${index + 1}: the Cost cell (${row.cost}) is inside the window`, row.costLeft >= 0 && row.costRight <= measured.viewportWidth, row);
          t.check(`${path}: row ${index + 1}: the Cost cell is not under the actions column`, row.costRight <= row.actionsLeft + 1, row);
          t.check(`${path}: row ${index + 1}: the action buttons stay inside the actions column`, row.actionButtons.length > 0 && row.actionButtons.every((b) => b.left >= row.actionsLeft - 1 && b.right <= row.actionsRight + 1), { actionsLeft: row.actionsLeft, actionsRight: row.actionsRight, buttons: row.actionButtons });
          t.check(`${path}: row ${index + 1}: the state text stays on one line`, row.stateLines.every((entry) => entry.lines === 1), row.stateLines);
        }
      }
    }
  },
  {
    id: 'ui.runs.state-filter-one-line',
    title: 'Agent Runs: a state chosen in the State filter ("Completed") stays on one line in the narrow select',
    routes: ['/runs'],
    async run(t) {
      const session = await t.open({ viewport: VIEWPORT });
      const { page } = session;
      await openPath(session, '/runs');
      const combo = page.getByRole('combobox', { name: 'State' });
      await combo.waitFor({ state: 'visible', timeout: 15_000 });
      await chooseOption(page, combo, 'Completed');
      await page.keyboard.press('Escape');
      await settle(page);
      const tag = page.locator('.run-history-filter-row .ant-select-selection-item').filter({ hasText: 'Completed' }).first();
      t.must('the chosen state is shown in the filter', await tag.isVisible(), 'no selected item');
      const shape = await tag.evaluate((element) => {
        const tops = new Set();
        const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
        for (let node = walker.nextNode(); node; node = walker.nextNode()) {
          if (!node.textContent.trim()) continue;
          const range = document.createRange();
          range.selectNodeContents(node);
          for (const rect of range.getClientRects()) tops.add(Math.round(rect.top));
        }
        const style = getComputedStyle(element.querySelector('.lari-status-tag') ?? element);
        return { lines: tops.size, whiteSpace: getComputedStyle(element).whiteSpace, overflowWrap: style.overflowWrap, text: element.innerText.trim() };
      });
      t.check('the state text is on one line ("Completed", not "Complete" and "d")', shape.lines === 1 && /^Completed$/.test(shape.text.replace(/\s+/g, ' ')), shape);
      t.check('the selected item does not wrap and the tag does not break inside a word', shape.whiteSpace === 'nowrap' && shape.overflowWrap !== 'anywhere' && shape.overflowWrap !== 'break-word', shape);
    }
  }
];
