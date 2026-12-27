import type { ToolCall } from '../../types';
import { t } from '../../i18n';
import { PERMISSIONS } from '../admin/adminPermissions';
import { useCanUse } from '../admin/useCanUse';

/** The home tool found nothing this person may use. */
export const homeGaveNothing = (tool: ToolCall): boolean => tool.toolName.startsWith('home.')
  && /home_not_granted|"total"\s*:\s*0\b/.test(tool.result ?? '');

/** Under an answer that could not reach a device: whoever manages the home is shown where to allow it. */
export function HomeAccessHint({ toolCalls }: { toolCalls: readonly ToolCall[] }) {
  // The signed-in person is read only when there is something to say: chat messages also render outside an AuthProvider.
  return toolCalls.some(homeGaveNothing) ? <HomeAccessLinks /> : null;
}

function HomeAccessLinks() {
  const canUse = useCanUse();
  if (!canUse(PERMISSIONS.integrationsManage)) return null;
  return (
    <p className="chat-notice" role="note">
      <a href="/admin/home?tab=people">{t('Open Smart home > People')}</a>
      {' · '}
      <a href="/admin/home?tab=entities">{t('Open Smart home > Devices')}</a>
    </p>
  );
}
