import React, { FormEvent, useEffect, useState } from 'react';
import { Alert, Button, Card, Col, Flex, Input, Layout, Row, Typography } from 'antd';
import { ArrowLeftOutlined, SaveOutlined } from '@ant-design/icons';
import { LariFormField as FormField, LariFormGrid as FormGrid } from '../../design-system/components/LariForm';
import { readResetFragment, resetPassword } from '../../services/passwordRecovery';
import { t } from '../../i18n';

/**
 * Sets a new password with the single-use token of a reset link. The token is kept only in memory: it is removed from the
 * address as soon as the page opens, so it does not stay in the history or in what the person copies.
 */
export default function ResetPasswordPage() {
  const [link] = useState(() => readResetFragment(window.location.hash));
  const [password, setPassword] = useState('');
  const [confirmation, setConfirmation] = useState('');
  const [isSaving, setIsSaving] = useState(false);
  const [done, setDone] = useState(false);
  const [error, setError] = useState<string | null>(null);
  // A used or expired link cannot be retried: the form gives way to how to get another one.
  const [deadLink, setDeadLink] = useState(false);

  useEffect(() => {
    if (window.location.hash) {
      window.history.replaceState(window.history.state, '', window.location.pathname);
    }
  }, []);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!link) return;
    setError(null);
    if (password.length < 10) {
      setError(t('Password must contain at least 10 characters.'));
      return;
    }
    if (password !== confirmation) {
      setError(t('The two passwords do not match.'));
      return;
    }
    setIsSaving(true);
    try {
      await resetPassword(link.tenantId, link.token, password);
      setDone(true);
    } catch (failure) {
      setDeadLink((failure as { code?: string }).code === 'invalid_reset_token');
      setError(failure instanceof Error ? failure.message : t('Could not complete the operation.'));
    } finally {
      setIsSaving(false);
    }
  };

  return (
    <Layout>
      <Layout.Content>
        <Row justify="center" align="middle" className="lari-u-min-height-100vh lari-u-padding-24px-12px lari-u-margin-left-0 lari-u-margin-right-0">
          <Col xs={24} sm={18} md={12} lg={9} xl={7}>
            <Card className="login-card">
              <form onSubmit={submit} noValidate>
                <Flex vertical gap="middle">
                  <Typography.Title level={1}>{t('Set a new password')}</Typography.Title>
                  {!link && (
                    <Alert type="warning" showIcon title={t('This link is incomplete or was already opened. Open the link again from the message you received.')} />
                  )}
                  {link && deadLink && error && <Alert type="error" showIcon title={error} />}
                  {(!link || deadLink) && (
                    <Typography.Text>{t('A reset link works once and expires. To get a new one, go back to sign in and choose “Forgot your password?”. If that option is not there, ask an administrator for a new link.')}</Typography.Text>
                  )}
                  {done && <Alert type="success" showIcon role="status" title={t('Your password was changed. Sign in with the new one.')} />}
                  {link && !done && !deadLink && (
                    <>
                      <FormGrid columns={1}>
                        <FormField label={t('New password')} required hint={t('Use at least 10 characters.')}><Input.Password aria-label={t('New password')} value={password} onChange={(event) => setPassword(event.target.value)} autoComplete="new-password" minLength={10} autoFocus required /></FormField>
                        <FormField label={t('Confirm the new password')} required><Input.Password aria-label={t('Confirm the new password')} value={confirmation} onChange={(event) => setConfirmation(event.target.value)} autoComplete="new-password" required /></FormField>
                      </FormGrid>
                      {error && <Alert type="error" showIcon title={error} />}
                      <Button htmlType="submit" type="primary" icon={<SaveOutlined aria-hidden />} loading={isSaving}>{t('Set new password')}</Button>
                    </>
                  )}
                  <Button type="link" icon={<ArrowLeftOutlined aria-hidden />} onClick={() => window.location.assign('/')}>{t('Back to sign in')}</Button>
                </Flex>
              </form>
            </Card>
          </Col>
        </Row>
      </Layout.Content>
    </Layout>
  );
}
