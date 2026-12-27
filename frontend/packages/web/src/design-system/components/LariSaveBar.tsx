import { Button, Flex, Typography } from 'antd';
import { t } from '../../i18n';
import './LariSaveBar.css';

export interface LariSaveBarProps {
  /** Shown only while something differs from what is stored. */
  dirty: boolean;
  saving?: boolean;
  /** Where the change is (the tab or card), said so the person knows what Save keeps. */
  section?: string;
  /** Why the change cannot be saved yet; said beside the disabled button. */
  blockedReason?: string;
  onSave: () => void;
  onDiscard: () => void;
}

/** The one place a settings page saves from: a bar that stays on screen while there are unsaved changes. */
export function LariSaveBar({ dirty, saving, section, blockedReason, onSave, onDiscard }: LariSaveBarProps) {
  if (!dirty) return null;
  return (
    <Flex className="lari-save-bar" gap="small" wrap align="center" role="region" aria-label={t('Unsaved changes')}>
      <Typography.Text strong>{t('Unsaved changes')}</Typography.Text>
      {section && <Typography.Text type="secondary">{t('Changed: {section}', { section })}</Typography.Text>}
      {blockedReason && <Typography.Text type="secondary">{blockedReason}</Typography.Text>}
      <Button type="primary" loading={saving} disabled={Boolean(blockedReason)} onClick={onSave}>{t('Save')}</Button>
      <Button disabled={saving} onClick={onDiscard}>{t('Discard changes')}</Button>
    </Flex>
  );
}
