import React from 'react';
import { t } from '../../i18n';

interface FrontendModuleBoundaryProps {
  moduleId: string;
  children: React.ReactNode;
}

interface FrontendModuleBoundaryState {
  hasError: boolean;
}

/** Prevents one optional module from taking down the host shell. */
export class FrontendModuleBoundary extends React.Component<
  FrontendModuleBoundaryProps,
  FrontendModuleBoundaryState
> {
  state: FrontendModuleBoundaryState = { hasError: false };

  static getDerivedStateFromError(): FrontendModuleBoundaryState {
    return { hasError: true };
  }

  render() {
    if (this.state.hasError) {
      return (
        <section role="alert" className="module-fallback">
          <h2>{t('Module unavailable')}</h2>
          <p>{t('The {module} module could not be loaded.', { module: this.props.moduleId })}</p>
          <button type="button" onClick={() => window.location.reload()}>
            {t('Reload module')}
          </button>
        </section>
      );
    }

    return this.props.children;
  }
}
