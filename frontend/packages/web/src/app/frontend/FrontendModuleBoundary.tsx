import React from 'react';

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
          <h2>Module unavailable</h2>
          <p>The {this.props.moduleId} module could not be loaded.</p>
          <button type="button" onClick={() => window.location.reload()}>
            Reload module
          </button>
        </section>
      );
    }

    return this.props.children;
  }
}
