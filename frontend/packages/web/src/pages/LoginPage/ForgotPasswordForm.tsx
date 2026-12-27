import React, { FormEvent, useState } from 'react';
import { Alert, Button, Flex, Input, Typography } from 'antd';
import { ArrowLeftOutlined, MailOutlined } from '@ant-design/icons';
import { LariFormField as FormField, LariFormGrid as FormGrid } from '../../design-system/components/LariForm';
import { requestPasswordReset } from '../../services/passwordRecovery';
import { t } from '../../i18n';

/** The "forgot your password" step of the sign-in card. */
export function ForgotPasswordForm({
  tenantId,
  onTenantChange,
  askTenant,
  initialIdentifier,
  onBack,
}: {
  tenantId: string;
  onTenantChange: (value: string) => void;
  askTenant: boolean;
  initialIdentifier: string;
  onBack: () => void;
}) {
  const [identifier, setIdentifier] = useState(initialIdentifier);
  const [isSending, setIsSending] = useState(false);
  const [sent, setSent] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setError(null);
    if (!tenantId.trim() || !identifier.trim()) {
      setError(t('Enter your username or email.'));
      return;
    }
    setIsSending(true);
    try {
      await requestPasswordReset(tenantId.trim(), identifier.trim());
      setSent(true);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : t('Could not complete the operation.'));
    } finally {
      setIsSending(false);
    }
  };

  return (
    <form onSubmit={submit} noValidate>
      <Flex vertical gap="middle">
        <Typography.Title level={1}>{t('Reset your password')}</Typography.Title>
        {sent ? (
          <Alert type="success" showIcon role="status" title={t('If an account matches, we sent it an email with a link to set a new password.')} />
        ) : (
          <>
            <Typography.Paragraph>{t('Enter your username or email and we will send you a link to set a new password.')}</Typography.Paragraph>
            <FormGrid columns={1}>
              {askTenant && (
                <FormField label={t('Organization')} required><Input aria-label={t('Organization')} value={tenantId} onChange={(event) => onTenantChange(event.target.value)} placeholder="tenant-id" autoComplete="organization" required /></FormField>
              )}
              <FormField label={t('Username or email')} required><Input aria-label={t('Username or email')} value={identifier} onChange={(event) => setIdentifier(event.target.value)} placeholder={t('your.username')} autoComplete="username" maxLength={254} autoFocus required /></FormField>
            </FormGrid>
            {error && <Alert type="error" showIcon title={error} />}
            <Button htmlType="submit" type="primary" icon={<MailOutlined aria-hidden />} loading={isSending}>{t('Send reset link')}</Button>
          </>
        )}
        <Button type="link" icon={<ArrowLeftOutlined aria-hidden />} onClick={onBack}>{t('Back to sign in')}</Button>
      </Flex>
    </form>
  );
}
