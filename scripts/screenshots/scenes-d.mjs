// Scenes, part D: the System status (health table, attention list, cards), the Storage and health tab and the Modules tab of the live stack.
// The module Configure dialogs (images 56 to 60) are not scene-driven here: on a stack with provider keys they would show key fields, so they stay as taken on a keyless host.
import { shot, fit, settle } from './lib.mjs';
import { open, tab, boxShot } from './scenes-b.mjs';

const status = async (browser, dark, height = 900, name = 'Status') => { const p = await open(browser, '/admin?tab=settings', { dark, wait: 1500, height }); await tab(p, 'Status', 2500); if (name !== 'Status') await tab(p, name, 2500); return p; };

export const scenes = {
  async 'system-status'({ browser }) { const p = await status(browser, false); await fit(p, { max: 2300 }); await shot(p, 'system-status'); await p.context().close(); },
  async 'system-status-dark'({ browser }) { const p = await status(browser, true); await fit(p, { max: 2300 }); await shot(p, 'system-status-dark'); await p.context().close(); },
  async 'system-storage-health'({ browser }) { const p = await status(browser, false, 900, 'Storage and health'); await fit(p, { max: 3800 }); await shot(p, 'system-storage-health'); await p.context().close(); },
  async 'system-storage-health-dark'({ browser }) { const p = await status(browser, true, 900, 'Storage and health'); await fit(p, { max: 3800 }); await shot(p, 'system-storage-health-dark'); await p.context().close(); },
  async 'system-modules'({ browser }) { const p = await status(browser, false, 900, 'Modules'); await fit(p, { max: 1900 }); await shot(p, 'system-modules'); await p.context().close(); },
};
