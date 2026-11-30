import { Tooltip, Typography } from 'antd';
import { describeUser, UserLabelSource } from '../../utils/userLabels';

/**
 * The person behind a stored user id, as every admin screen prints it (the `by ...` of a "Last updated" line, a "User" column):
 * the display name; for an account that no longer exists (or that this viewer cannot look up) "Unknown user" with the short id
 * in a tooltip. A raw id is never the main text. Renders nothing for an empty id.
 */
export function LariUserLabel({
  userId,
  users,
  knownName,
  fallback,
}: {
  userId?: string | null;
  users?: readonly UserLabelSource[] | null;
  /** A name the server already resolved for this id (it wins). */
  knownName?: string | null;
  /** Shown when there is no id at all (for example "—"). */
  fallback?: string;
}) {
  const label = describeUser(userId, users, knownName);
  if (!label.text) return fallback ? <>{fallback}</> : null;
  if (!label.hint) return <span data-testid="user-label">{label.text}</span>;
  return (
    <Tooltip title={label.hint}>
      <Typography.Text data-testid="user-label" data-user-known="false" italic>{label.text}</Typography.Text>
    </Tooltip>
  );
}
