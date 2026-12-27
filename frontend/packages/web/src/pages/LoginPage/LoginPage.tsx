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
import { ForgotPasswordForm } from './ForgotPasswordForm';
import { TurnstileChallenge } from './TurnstileChallenge';
import { t } from '../../i18n';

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
    humanChallenge,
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
  const [isRecovering, setIsRecovering] = useState(false);
  const [isSubmitting, setIsSubmitting] = useState(false);
  const [validationError, setValidationError] = useState<string | null>(null);
  const [bootstrapCode, setBootstrapCode] = useState('');
  const [notice, setNotice] = useState<string | null>(null);
  const [challengeToken, setChallengeToken] = useState<string | null>(null);
  // Each answer is accepted once: a new attempt draws the widget again.
  const [challengeRound, setChallengeRound] = useState(0);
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
    setNotice(null);

    const normalizedTenantId = effectiveTenantId.trim();
    const normalizedIdentifier = identifier.trim();
    const normalizedUserName = userName.trim();
    const normalizedDisplayName = displayName.trim();
    if (!normalizedTenantId) {
      setValidationError(t('Enter an organization before continuing.'));
      return;
    }
    if (requiresProfileFields && normalizedUserName.length < 3) {
      setValidationError(t('Username must contain at least 3 characters.'));
      return;
    }
    if (requiresProfileFields && !normalizedDisplayName) {
      setValidationError(t('Enter your display name.'));
      return;
    }
    if (!requiresProfileFields && !password) {
      setValidationError(t('Enter your password.'));
      return;
    }
    if (!requiresProfileFields && !normalizedIdentifier) {
      setValidationError(t('Enter your username or email.'));
      return;
    }
    if (requiresProfileFields && !/^[^\s@]+@[^\s@]+$/.test(email.trim())) {
      setValidationError(t('Enter a valid email address.'));
      return;
    }
    // The length rule is for choosing a password; a sign-in sends whatever the account has.
    if (requiresProfileFields && password.length < 10) {
      setValidationError(t('Password must contain at least 10 characters.'));
      return;
    }
    if (authStatus.requiresBootstrap && authStatus.bootstrapCodeRequired && !bootstrapCode.trim()) {
      setValidationError(t('Enter the setup code.'));
      return;
    }

    setIsSubmitting(true);
    try {
      if (authStatus.requiresBootstrap) {
        await bootstrap(normalizedTenantId, normalizedUserName, email.trim(), normalizedDisplayName, password, bootstrapCode.trim() || undefined);
      } else if (effectiveMode === 'register') {
        if (await register(normalizedTenantId, normalizedUserName, email.trim(), normalizedDisplayName, password)) {
          setMode('login');
          setIdentifier(email.trim());
          setPassword('');
          setNotice(t('If this email was not registered yet, the account was created. Sign in to continue.'));
        }
      } else {
        await login(normalizedTenantId, normalizedIdentifier, password, challengeToken ?? undefined);
      }
    } catch {
      // AuthContext exposes the reader-facing error.
    } finally {
      setIsSubmitting(false);
      setChallengeRound((round) => round + 1);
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
                    <Typography.Text type="secondary">{t('Two-factor verification')}</Typography.Text>
                    <Typography.Title level={1}>{t('Confirm your identity')}</Typography.Title>
                    <Typography.Paragraph>
                      {t('Enter the 6-digit code from your authenticator app, or a recovery code.')}
                    </Typography.Paragraph>
                    <FormGrid columns={1}><FormField label={t('Code')} required><Input
                        aria-label={t('MFA code')}
                        value={mfaCode}
                        onChange={(event) => setMfaCode(event.target.value.trim())}
                        placeholder="123456"
                        // Recovery codes have letters: a numeric keypad would keep a phone from typing them.
                        autoCapitalize="characters"
                        spellCheck={false}
                        autoComplete="one-time-code"
                        autoFocus
                        required
                      /></FormField></FormGrid>
                    {error && <Alert type="error" showIcon title={error} />}
                    <Button
                      htmlType="submit"
                      type="primary"
                      icon={<ArrowRightOutlined aria-hidden />}
                      loading={isSubmitting}
                      disabled={!mfaCode}
                    >
                      {t('Confirm')}
                    </Button>
                    <Button
                      type="link"
                      icon={<ArrowLeftOutlined aria-hidden />}
                      onClick={() => {
                        setMfaCode('');
                        cancelMfaChallenge();
                      }}
                    >
                      {t('Back to login')}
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

  if (isRecovering && authStatus.passwordRecoveryEnabled) {
    return (
      <Layout>
        <Layout.Content>
          <Row justify="center" align="middle" className="lari-u-min-height-100vh lari-u-padding-24px-12px lari-u-margin-left-0 lari-u-margin-right-0">
            <Col xs={24} sm={18} md={12} lg={9} xl={7}>
              <Card className="login-card">
                <ForgotPasswordForm
                  tenantId={effectiveTenantId}
                  onTenantChange={setTenantId}
                  askTenant={!isSingleTenant}
                  initialIdentifier={identifier}
                  onBack={() => setIsRecovering(false)}
                />
              </Card>
            </Col>
          </Row>
        </Layout.Content>
      </Layout>
    );
  }

  const title = authStatus.requiresBootstrap
    ? t('Create the administrator')
    : effectiveMode === 'register'
      ? t('Create your account')
      : t('Welcome back');

  return (
    <Layout>
      <Layout.Content>
        <Row justify="center" align="middle" className="lari-u-min-height-100vh lari-u-padding-24px-12px lari-u-margin-left-0 lari-u-margin-right-0">
          <Col xs={24} sm={18} md={12} lg={9} xl={7}>
            <Card className="login-card">
              <form onSubmit={submit} noValidate>
                <Flex vertical gap="middle">
                  <Image src={brandLogo} alt="Lari.AI" preview={false} width={72} />
                  <Space>
                    <UserOutlined aria-hidden />
                    <Typography.Text type="secondary">
                      {authStatus.requiresBootstrap
                        ? t('Initial setup')
                        : effectiveMode === 'register'
                          ? t('New access')
                          : t('Workspace access')}
                    </Typography.Text>
                  </Space>
                  <Typography.Title level={1}>{title}</Typography.Title>
                  <Typography.Paragraph>
                    {authStatus.requiresBootstrap
                      ? t('This is the first access. Register the account responsible for this environment.')
                      : effectiveMode === 'register'
                        ? t('Your access will receive the default permissions set by the administrator.')
                        : authStatus.googleAuthenticationEnabled || authStatus.gitHubAuthenticationEnabled
                          ? t('Use your username, email, or a connected provider to continue.')
                          : t('Sign in with your username or email.')}
                  </Typography.Paragraph>

                  <FormGrid columns={1}>
                  {!isSingleTenant && (
                    <FormField label={t('Organization')} required><Input
                        aria-label={t('Organization')}
                        value={tenantId}
                        onChange={(event) => setTenantId(event.target.value)}
                        placeholder="tenant-id"
                        autoComplete="organization"
                        required
                      /></FormField>
                  )}

                  {requiresProfileFields ? (
                    <>
                      <FormField label={t('Username')} required><Input aria-label={t('Username')} value={userName} onChange={(event) => setUserName(event.target.value)} placeholder={t('your.username')} autoComplete="username" minLength={3} maxLength={32} required /></FormField>
                      <FormField label={t('Display name')} required><Input aria-label={t('Display name')} value={displayName} onChange={(event) => setDisplayName(event.target.value)} placeholder={t('Your name')} autoComplete="name" maxLength={120} required /></FormField>
                      <FormField label={t('Email')} required><Input aria-label={t('Email')} type="email" value={email} onChange={(event) => setEmail(event.target.value)} placeholder={t('you@company.com')} autoComplete="email" maxLength={254} required /></FormField>
                    </>
                  ) : (
                    <FormField label={t('Username or email')} required><Input aria-label={t('Username or email')} value={identifier} onChange={(event) => setIdentifier(event.target.value)} placeholder={t('your.username')} autoComplete="username" maxLength={254} required /></FormField>
                  )}

                  <FormField label={t('Password')} required hint={requiresProfileFields ? t('Use at least 10 characters.') : undefined}><Input.Password
                      aria-label={t('Password')}
                      value={password}
                      onChange={(event) => setPassword(event.target.value)}
                      placeholder={requiresProfileFields ? t('At least 10 characters') : undefined}
                      autoComplete={requiresProfileFields ? 'new-password' : 'current-password'}
                      minLength={requiresProfileFields ? 10 : undefined}
                      required
                    /></FormField>
                  {authStatus.requiresBootstrap && authStatus.bootstrapCodeRequired && (
                    <FormField label={t('Setup code')} required hint={t('The code kept in the secrets of this installation.')}><Input.Password
                        aria-label={t('Setup code')}
                        value={bootstrapCode}
                        onChange={(event) => setBootstrapCode(event.target.value)}
                        autoComplete="off"
                        required
                      /></FormField>
                  )}
                  </FormGrid>

                  {!requiresProfileFields && authStatus.passwordRecoveryEnabled && (
                    <Flex justify="end">
                      <Button type="link" onClick={() => { setValidationError(null); setIsRecovering(true); }}>{t('Forgot your password?')}</Button>
                    </Flex>
                  )}

                  {!requiresProfileFields && !authStatus.passwordRecoveryEnabled && (
                    <Typography.Text type="secondary">{t('Forgot your password? Ask your administrator.')}</Typography.Text>
                  )}

                  {!requiresProfileFields && humanChallenge && (
                    <TurnstileChallenge key={challengeRound} siteKey={humanChallenge.siteKey} onToken={setChallengeToken} />
                  )}

                  {notice && <Alert type="info" showIcon role="status" title={notice} />}
                  {(validationError || error) && <Alert type="error" showIcon title={validationError || error} />}

                  <Button htmlType="submit" type="primary" icon={<ArrowRightOutlined aria-hidden />} loading={isSubmitting}>
                    {authStatus.requiresBootstrap
                      ? t('Create administrator account')
                      : effectiveMode === 'register'
                        ? t('Create my account')
                        : t('Sign in to Lari.AI')}
                  </Button>

                  {!authStatus.requiresBootstrap
                    && (authStatus.googleAuthenticationEnabled || authStatus.gitHubAuthenticationEnabled) && (
                    <>
                      <Divider plain>{t('or continue with')}</Divider>
                      <Space orientation="vertical" className="lari-u-width-100-percent">
                        {authStatus.googleAuthenticationEnabled && (
                          <Button block icon={<GoogleOutlined aria-hidden />} onClick={() => startExternalLogin('google', effectiveTenantId)}>Google</Button>
                        )}
                        {authStatus.gitHubAuthenticationEnabled && (
                          <Button block icon={<GithubOutlined aria-hidden />} onClick={() => startExternalLogin('github', effectiveTenantId)}>GitHub</Button>
                        )}
                      </Space>
                    </>
                  )}

                  {!authStatus.requiresBootstrap && authStatus.passwordRegistrationEnabled && (
                    <Button type="link" onClick={() => setMode((current) => current === 'login' ? 'register' : 'login')}>
                      {effectiveMode === 'login' ? t("Don't have access yet? Create an account") : t('Already have an account? Sign in')}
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




