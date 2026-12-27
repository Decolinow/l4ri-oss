import React, { useState } from 'react';
import { Button } from 'antd';
import { LariFormField, LariFormFooter, LariFormInput } from '../../design-system/components/LariForm';
import { LariModal } from '../../design-system/components/LariModal';
import { t } from '../../i18n';

/** The longest conversation name the API accepts (`SessionsController.MaxTitleLength`). */
export const MAX_CONVERSATION_NAME_LENGTH = 120;

/**
 * One field dialog that renames a conversation. The name is checked here (blank, too long) before the request, the request's own
 * refusal is shown inside the dialog, and the dialog stays open until the host accepted the new name.
 */
export function RenameConversationDialog({
  currentName,
  onSave,
  onClose,
}: {
  /** The name shown now; empty for a conversation without a title. */
  currentName: string;
  /** Saves the trimmed name. Rejects with an `Error` whose message is shown in the dialog. */
  onSave: (name: string) => Promise<void>;
  onClose: () => void;
}) {
  const [name, setName] = useState(currentName);
  const [isSaving, setIsSaving] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const trimmed = name.trim();
  const fieldError = trimmed.length > MAX_CONVERSATION_NAME_LENGTH
    ? t('Use at most {max} characters.', { max: MAX_CONVERSATION_NAME_LENGTH })
    : undefined;
  const unchanged = trimmed === currentName.trim();
  const blockedReason = !trimmed ? t('Required: Name') : unchanged ? t('No changes to save.') : undefined;

  const submit = async (event: React.FormEvent) => {
    event.preventDefault();
    if (isSaving || blockedReason || fieldError) return;
    setIsSaving(true);
    setError(null);
    try {
      await onSave(trimmed);
      onClose();
    } catch (saveError) {
      setError(saveError instanceof Error ? saveError.message : t('Could not rename this conversation. Please try again.'));
      setIsSaving(false);
    }
  };

  return (
    <LariModal title={t('Rename conversation')} onClose={onClose} error={error}>
      <form onSubmit={submit} noValidate>
        <LariFormField label={t('Name')} required error={fieldError}>
          <LariFormInput
            value={name}
            onChange={(event) => setName(event.target.value)}
            autoFocus
            autoComplete="off"
            maxLength={MAX_CONVERSATION_NAME_LENGTH + 20}
          />
        </LariFormField>
        <LariFormFooter onCancel={onClose} cancelDisabled={isSaving} blockedReason={blockedReason}>
          <Button type="primary" htmlType="submit" loading={isSaving} disabled={Boolean(blockedReason || fieldError)}>
            {t('Save')}
          </Button>
        </LariFormFooter>
      </form>
    </LariModal>
  );
}
