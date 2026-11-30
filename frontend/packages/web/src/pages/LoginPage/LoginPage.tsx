import React, { FormEvent, useEffect, useState } from 'react';
import { useAuth } from '../../app/AuthContext';
import logo from '../../assets/logo.svg';
import logoLight from '../../assets/logo-light.svg';
import { useOptionalLariTheme } from '../../design-system/theme/LariThemeProvider';
import {
  Alert,
  Button,
  Card,
  Col,
  Divider,
  Flex,
  Image,
  Input,
  Layout,
  Row,
  Space,
  Typography,
} from 'antd';
import {
  ArrowLeftOutlined,
  ArrowRightOutlined,
  GithubOutlined,
  GoogleOutlined,
  UserOutlined,
} from '@ant-design/icons';
import { LariFormField as FormField, LariFormGrid as FormGrid } from '../../design-system/components/LariForm';

type AuthMode = 'login' | 'register';

export default function LoginPage() {
  const {
    login,
    mfaChallengeCode,
    verifyMfaChallenge,
    cancelMfaChallenge,
    bootstrap,
    register,
    startExternalLogin,
    refreshAuthStatus,
    authStatus,
    error,
  } = useAuth();
  // The wordmark is white in the dark-theme asset; the light-theme asset keeps it readable on a white card.
  const brandLogo = useOptionalLariTheme()?.mode === 'dark' ? logo : logoLight;
  const [mode, setMode] = useState<AuthMode>('login');
  const [tenantId, setTenantId] = useState(
    () => sessionStorage.getItem('lari.tenant') || ''
  );
  const [identifier, setIdentifier] = useState('');
  const [userName, setUserName] = useState('');
  const [email, setEmail] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [password, setPassword] = useState('');
  const [mfaCode, setMfaCode] = useState('');
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [validationError, setValidationError] = useState<string | null>(null);
  // Registration can only ever be shown while the server reports it as
  // enabled — if that flag flips off (or a stale `mode` was already
  // 'register'), fall back to 'login' without needing a syncing effect.
  const effectiveMode: AuthMode = authStatus.registrationEnabled ? mode : 'login';
  const requiresProfileFields = authStatus.requiresBootstrap || effectiveMode === 'register';
  const isSingleTenant = authStatus.tenantMode === 'SingleTenant';
  const effectiveTenantId = isSingleTenant
    ? (authStatus.tenantId || '')
    : tenantId;

  useEffect(() => {
    const timeout = window.setTimeout(() => {
      refreshAuthStatus(isSingleTenant ? undefined : tenantId).catch(() => undefined);
    }, 350);
    return () => window.clearTimeout(timeout);
  }, [isSingleTenant, refreshAuthStatus, tenantId]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setValidationError(null);

    const normalizedTenantId = effectiveTenantId.trim();
    const normalizedIdentifier = identifier.trim();
    const normalizedUserName = userName.trim();
    const normalizedDisplayName = displayName.trim();
    if (!normalizedTenantId) {
      setValidationError('Enter a tenant before continuing.');
      return;
    }
    if (requiresProfileFields && normalizedUserName.length < 3) {
      setValidationError('Username must contain at least 3 characters.');
      return;
    }
    if (requiresProfileFields && !normalizedDisplayName) {
      setValidationError('Enter your display name.');
      return;
    }
    if (!requiresProfileFields && !normalizedIdentifier) {
      setValidationError('Enter your username or email.');
      return;
    }
    if (password.length < 8) {
      setValidationError('Password must contain at least 8 characters.');
      return;
    }

    setIsSubmitting(true);
    try {
      if (authStatus.requiresBootstrap) {
        await bootstrap(normalizedTenantId, normalizedUserName, email.trim(), normalizedDisplayName, password);
      } else if (effectiveMode === 'register') {
        await register(normalizedTenantId, normalizedUserName, email.trim(), normalizedDisplayName, password);
      } else {
        await login(normalizedTenantId, normalizedIdentifier, password);
      }
    } catch {
      // AuthContext exposes the reader-facing error.
    } finally {
      setIsSubmitting(false);
    }
  };

  const submitMfa = async (event: FormEvent) => {
    event.preventDefault();
    setIsSubmitting(true);
    try {
      await verifyMfaChallenge(mfaCode);
      setMfaCode('');
    } catch {
      // AuthContext exposes the reader-facing error.
    } finally {
      setIsSubmitting(false);
    }
  };

  if (mfaChallengeCode) {
    return (
      <Layout>
        <Layout.Content>
          <Row justify="center" align="middle" className="lari-u-min-height-100vh lari-u-padding-24px">
            <Col xs={24} sm={18} md={12} lg={8} xl={6}>
              <Card className="login-card">
                <form onSubmit={submitMfa}>
                  <Flex vertical gap="middle">
                    <Image src={brandLogo} alt="Lari.AI" preview={false} width={64} />
                    <Typography.Text type="secondary">Two-factor verification</Typography.Text>
                    <Typography.Title level={1}>Confirm your identity</Typography.Title>
                    <Typography.Paragraph>
                      Enter the 6-digit code from your authenticator app, or a recovery code.
                    </Typography.Paragraph>
                    <FormGrid columns={1}><FormField label="Code" required><Input
                        aria-label="MFA code"
                        value={mfaCode}
                        onChange={(event) => setMfaCode(event.target.value.trim())}
                        placeholder="123456"
                        inputMode="numeric"
                        autoComplete="one-time-code"
                        autoFocus
                        required
                      /></FormField></FormGrid>
                    {error && <Alert type="error" showIcon title={error} />}
                    <Button
                      htmlType="submit"
                      type="primary"
                      icon={<ArrowRightOutlined />}
                      loading={isSubmitting}
                      disabled={!mfaCode}
                    >
                      Confirm
                    </Button>
                    <Button
                      type="link"
                      icon={<ArrowLeftOutlined />}
                      onClick={() => {
                        setMfaCode('');
                        cancelMfaChallenge();
                      }}
                    >
                      Back to login
                    </Button>
                  </Flex>
                </form>
              </Card>
            </Col>
          </Row>
        </Layout.Content>
      </Layout>
    );
  }

  const title = authStatus.requiresBootstrap
    ? 'Create the administrator'
    : effectiveMode === 'register'
      ? 'Create your account'
      : 'Welcome back';

  return (
    <Layout>
      <Layout.Content>
        <Row justify="center" align="middle" className="lari-u-min-height-100vh lari-u-padding-24px-12px lari-u-margin-left-0 lari-u-margin-right-0">
          <Col xs={24} sm={18} md={12} lg={9} xl={7}>
            <Card className="login-card">
              <form onSubmit={submit}>
                <Flex vertical gap="middle">
                  <Image src={brandLogo} alt="Lari.AI" preview={false} width={72} />
                  <Space>
                    <UserOutlined />
                    <Typography.Text type="secondary">
                      {authStatus.requiresBootstrap
                        ? 'Initial setup'
                        : effectiveMode === 'register'
                          ? 'New access'
                          : 'Workspace access'}
                    </Typography.Text>
                  </Space>
                  <Typography.Title level={1}>{title}</Typography.Title>
                  <Typography.Paragraph>
                    {authStatus.requiresBootstrap
                      ? 'This is the first access. Register the account responsible for this environment.'
                      : effectiveMode === 'register'
                        ? 'Your access will receive the default permissions set by the administrator.'
                        : 'Use your username, email, or a connected provider to continue.'}
                  </Typography.Paragraph>

                  <FormGrid columns={1}>
                  {!isSingleTenant && (
                    <FormField label="Tenant" required><Input
                        aria-label="Tenant"
                        value={tenantId}
                        onChange={(event) => setTenantId(event.target.value)}
                        placeholder="tenant-id"
                        autoComplete="organization"
                        required
                      /></FormField>
                  )}

                  {requiresProfileFields ? (
                    <>
                      <FormField label="Username" required><Input aria-label="Username" value={userName} onChange={(event) => setUserName(event.target.value)} placeholder="your.username" autoComplete="username" minLength={3} maxLength={32} required /></FormField>
                      <FormField label="Display name" required><Input aria-label="Display name" value={displayName} onChange={(event) => setDisplayName(event.target.value)} placeholder="Your name" autoComplete="name" maxLength={120} required /></FormField>
                      <FormField label="Email" required><Input aria-label="Email" type="email" value={email} onChange={(event) => setEmail(event.target.value)} placeholder="you@company.com" autoComplete="email" maxLength={254} required /></FormField>
                    </>
                  ) : (
                    <FormField label="Username or email" required><Input aria-label="Username or email" value={identifier} onChange={(event) => setIdentifier(event.target.value)} placeholder="your.username" autoComplete="username" maxLength={254} required /></FormField>
                  )}

                  <FormField label="Password" required hint={requiresProfileFields ? 'Use at least 8 characters.' : undefined}><Input.Password
                      aria-label="Password"
                      value={password}
                      onChange={(event) => setPassword(event.target.value)}
                      placeholder="At least 8 characters"
                      autoComplete={requiresProfileFields ? 'new-password' : 'current-password'}
                      minLength={8}
                      required
                    /></FormField>
                  </FormGrid>

                  {(validationError || error) && <Alert type="error" showIcon title={validationError || error} />}

                  <Button htmlType="submit" type="primary" icon={<ArrowRightOutlined />} loading={isSubmitting}>
                    {authStatus.requiresBootstrap
                      ? 'Create administrator account'
                      : effectiveMode === 'register'
                        ? 'Create my account'
                        : 'Sign in to Lari.AI'}
                  </Button>

                  {!authStatus.requiresBootstrap
                    && (authStatus.googleAuthenticationEnabled || authStatus.gitHubAuthenticationEnabled) && (
                    <>
                      <Divider plain>or continue with</Divider>
                      <Space orientation="vertical" className="lari-u-width-100-percent">
                        {authStatus.googleAuthenticationEnabled && (
                          <Button block icon={<GoogleOutlined />} onClick={() => startExternalLogin('google', effectiveTenantId)}>Google</Button>
                        )}
                        {authStatus.gitHubAuthenticationEnabled && (
                          <Button block icon={<GithubOutlined />} onClick={() => startExternalLogin('github', effectiveTenantId)}>GitHub</Button>
                        )}
                      </Space>
                    </>
                  )}

                  {!authStatus.requiresBootstrap && authStatus.passwordRegistrationEnabled && (
                    <Button type="link" onClick={() => setMode((current) => current === 'login' ? 'register' : 'login')}>
                      {effectiveMode === 'login' ? "Don't have access yet? Create an account" : 'Already have an account? Sign in'}
                    </Button>
                  )}
                </Flex>
              </form>
            </Card>
          </Col>
        </Row>
      </Layout.Content>
    </Layout>
  );
}




