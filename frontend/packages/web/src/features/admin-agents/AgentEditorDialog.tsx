import { ReactNode, useCallback, useEffect, useRef, useState } from 'react';
import { Button, Modal } from 'antd';
import { useDialogTabWrap, useRestoreFocus } from '../../design-system/hooks/useDialogFocus';
import './agentEditor.css';
import { LariHeadingLevelContext } from '../../design-system/components/LariSectionTitle';
import { t } from '../../i18n';

export interface AgentEditorSectionLink {
  id: string;
  label: string;
}

/** The dialog of the agent editor: antd's modal with the focus rules of the shared dialogs and its own layout class. */
export function AgentEditorDialog({
  title,
  onClose,
  footer,
  children,
}: {
  title: string;
  /** Escape, the close icon, the backdrop and the footer's Cancel all end here; the caller asks about unsaved changes. */
  onClose: () => void;
  footer?: ReactNode;
  children: ReactNode;
}) {
  useDialogTabWrap();
  useRestoreFocus();
  return (
    <Modal
      open
      title={title}
      onCancel={onClose}
      width={1040}
      footer={footer ?? (
        <Button type="primary" onClick={onClose}>{t('Close')}</Button>
      )}
      className="agent-editor-modal"
      classNames={{ body: 'agent-editor__body' }}
    >
      {children}
    </Modal>
  );
}

/**
 * Section navigation: a rail beside the form on a wide dialog, a strip of chips above it on a phone. It scrolls the form to a
 * section and marks the one in view.
 */
export function AgentEditorNav({ sections }: { sections: AgentEditorSectionLink[] }) {
  const navRef = useRef<HTMLElement | null>(null);
  const [active, setActive] = useState(sections[0]?.id ?? '');
  // The list is rebuilt on every render of the editor; the listener only has to follow a change of its ids.
  const idsKey = sections.map((section) => section.id).join('|');

  const scrollRoot = useCallback(
    () => navRef.current?.closest<HTMLElement>('.agent-editor__body') ?? null,
    []
  );

  useEffect(() => {
    const root = scrollRoot();
    if (!root) return undefined;
    let frame = 0;
    const update = () => {
      frame = 0;
      const top = root.getBoundingClientRect().top;
      let current = idsKey.split('|')[0] ?? '';
      for (const id of idsKey.split('|')) {
        const element = document.getElementById(id);
        if (element && element.getBoundingClientRect().top - top <= 96) current = id;
      }
      // At the very bottom the last section is the one in view even when it is short.
      if (root.scrollTop + root.clientHeight >= root.scrollHeight - 2 && root.scrollTop > 0) {
        current = idsKey.split('|').pop() ?? current;
      }
      setActive(current);
    };
    const onScroll = () => { if (!frame) frame = window.requestAnimationFrame(update); };
    root.addEventListener('scroll', onScroll, { passive: true });
    return () => {
      root.removeEventListener('scroll', onScroll);
      if (frame) window.cancelAnimationFrame(frame);
    };
  }, [scrollRoot, idsKey]);

  // On a phone the sections are a strip that scrolls sideways: keep the chip of the section in view centred.
  useEffect(() => {
    const list = navRef.current?.querySelector('ul');
    const chip = navRef.current?.querySelector<HTMLElement>('[aria-current]');
    if (!list || !chip || list.scrollWidth <= list.clientWidth) return;
    const offset = chip.getBoundingClientRect().left - list.getBoundingClientRect().left - (list.clientWidth - chip.clientWidth) / 2;
    list.scrollLeft += offset;
  }, [active]);

  const go = (id: string) => {
    const element = document.getElementById(id);
    if (!element) return;
    setActive(id);
    const reduce = typeof window.matchMedia === 'function' && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    element.scrollIntoView?.({ block: 'start', behavior: reduce ? 'auto' : 'smooth' });
  };

  return (
    <nav ref={navRef} className="agent-editor__nav" aria-label={t('Editor sections')}>
      <ul>
        {sections.map((section) => (
          <li key={section.id}>
            <Button
              type="text"
              className={`agent-editor__nav-item${active === section.id ? ' agent-editor__nav-item--active' : ''}`}
              aria-current={active === section.id ? 'location' : undefined}
              onClick={() => go(section.id)}
            >
              {section.label}
            </Button>
          </li>
        ))}
      </ul>
    </nav>
  );
}

/** One group of the form: an anchor for the navigation and a heading (a single-section group lets its section be the heading). */
export function AgentEditorGroup({
  id,
  title,
  hidden = false,
  children,
}: {
  id: string;
  /** A group of another step of the New agent dialog: kept mounted, not shown. */
  hidden?: boolean;
  /** Heading of a group with several sections; omit it when the group is one section that carries its own title. */
  title?: string;
  children: ReactNode;
}) {
  return (
    <div id={id} className="agent-editor__group" hidden={hidden}>
      {title && <h2 className="agent-editor__group-title">{title}</h2>}
      <LariHeadingLevelContext.Provider value={title ? 3 : 2}>{children}</LariHeadingLevelContext.Provider>
    </div>
  );
}
