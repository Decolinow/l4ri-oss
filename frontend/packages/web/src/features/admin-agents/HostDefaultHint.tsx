import { Button } from 'antd';
import type { AdminAgent } from '../../types';
import { describeHostValue, draftPatchForField, hostDefaultOf } from './agentOverrides';
import { t } from '../../i18n';

/**
 * "Host default: X" under an editor field the tenant has customized, with a link that puts the field back to the host
 * value in the draft (the change is saved with the rest of the agent). Renders nothing for a field that is not customized.
 */
export function HostDefaultHint({
  agent,
  field,
  onReset,
}: {
  agent: AdminAgent | null;
  field: string;
  onReset?: (patch: Record<string, unknown>) => void;
}) {
  if (!agent) return null;
  const host = hostDefaultOf(agent, field);
  if (!host) return null;
  const patch = draftPatchForField(field, host.value);
  return (
    <span className="host-default-hint" data-field={field}>
      {t('Server default: {value}', { value: describeHostValue(field, host.value) })}
      {patch && onReset && (
        <>
          {' · '}
          <Button type="link" size="small" className="host-default-hint__reset" onClick={() => onReset(patch)}>
            {t('Use server default')}
          </Button>
        </>
      )}
    </span>
  );
}
