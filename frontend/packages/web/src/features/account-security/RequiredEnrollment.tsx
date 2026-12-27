import React, { useState } from 'react';
import { Alert, Button, Col, Image, Layout, Row } from 'antd';
import { useAuth } from '../../app/AuthContext';
import logo from '../../assets/logo.svg';
import logoLight from '../../assets/logo-light.svg';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import { t } from '../../i18n';
import { TwoFactorSection } from './TwoFactorSection';

/** The only screen of an account that must set up two-step verification before using anything else. */
export function RequiredEnrollment({ onDone }: { onDone: () => void }) {
  const { logout } = useAuth();
  // Once the recovery codes are on screen the step is done; only saving them is left.
  const [enabled, setEnabled] = useState(false);
  const brandLogo = useOptionalLariTheme()?.mode === 'dark' ? logo : logoLight;
  return (
    <Layout>
      <Layout.Content>
        <Row justify="center" align="middle" className="lari-u-min-height-100vh lari-u-padding-24px-12px lari-u-margin-left-0 lari-u-margin-right-0">
          <Col xs={24} sm={18} md={14} lg={10} xl={8}>
            <Image src={brandLogo} alt="Lari.AI" preview={false} width={64} />
            {!enabled && (
              <Alert
                type="warning"
                showIcon
                title={t('Administrator accounts need two-step verification. Set it up to continue.')}
              />
            )}
            <TwoFactorSection onDone={onDone} onEnabled={() => setEnabled(true)} />
            <Button type="link" onClick={() => void logout()}>{t('Sign out')}</Button>
          </Col>
        </Row>
      </Layout.Content>
    </Layout>
  );
}
