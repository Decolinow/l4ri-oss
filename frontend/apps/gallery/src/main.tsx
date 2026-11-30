import React from 'react';
import { createRoot } from 'react-dom/client';
import 'antd/dist/reset.css';
import '@lari/web/styles.css';
import '@lari-internal/app/App.css';
import './gallery.css';
import { LariThemeProvider, useLariTheme } from '@lari-internal/design-system/theme';
import { Button, Layout } from 'antd';
import { sections } from './sections';
import { TokenProbe } from './probe';

function useHash() {
  const read = () => location.hash.replace(/^#\/?/, '') || 'index';
  const [hash, setHash] = React.useState(read);
  React.useEffect(() => {
    const onChange = () => setHash(read());
    addEventListener('hashchange', onChange);
    return () => removeEventListener('hashchange', onChange);
  }, []);
  return hash;
}

function ThemeSwitch() {
  const { mode, toggleMode } = useLariTheme();
  return <Button size="small" onClick={toggleMode} data-testid="theme-switch">Theme: {mode}</Button>;
}

function Index() {
  const groups = sections.reduce<Record<string, typeof sections>>((acc, section) => {
    const key = section.id.split('-')[0];
    (acc[key] ??= []).push(section);
    return acc;
  }, {});
  return (
    <div className="gallery-util-padding-24px-ac532f8 gallery-util-max-width-1000px-788cc75 gallery-util-margin-0-auto-2d92f77" >
      <div className="gallery-util-display-flex-c40d127 gallery-util-justify-content-space-between-40cb37b gallery-util-align-items-center-6a4ecdf" >
        <h2>Design system gallery</h2>
        <ThemeSwitch />
      </div>
      {Object.entries(groups).map(([group, items]) => (
        <section key={group}>
          <h3 className="gallery-util-text-transform-capitalize-78f1101" >{group}</h3>
          <ul>{items.map((s) => <li key={s.id}><a href={`#/${s.id}`}>{s.id}</a> - {s.title}</li>)}</ul>
        </section>
      ))}
    </div>
  );
}

function Gallery() {
  const id = useHash();
  const { mode } = useLariTheme();
  const section = sections.find((s) => s.id === id);
  if (!section) return <Index />;
  const Section = section.render;
  return (
    <div data-section={section.id} data-mode={mode}>
      {section.bare ? <Section /> : (
        <Layout className="gallery-util-min-height-100vh-b2bcbe3" >
          <div className="gallery-util-padding-24px-ac532f8 gallery-util-max-width-1400px-7dab080 gallery-util-margin-0-auto-2d92f77 gallery-util-width-100-16000cc" >
            <div className="gallery-util-font-size-11px-a114530 gallery-util-opacity-0-6-31127fe gallery-util-margin-bottom-12px-5beb8fb gallery-util-font-family-monospace-3557948 gallery-util-display-flex-c40d127 gallery-util-gap-12px-ce68bff gallery-util-align-items-center-6a4ecdf" >
              <a href="#/index">index</a>
              <span>[{section.id}] {section.title} | theme: {mode}</span>
              <ThemeSwitch />
            </div>
            <Section />
          </div>
        </Layout>
      )}
      <TokenProbe />
    </div>
  );
}

createRoot(document.getElementById('root')!).render(<LariThemeProvider><Gallery /></LariThemeProvider>);
