import { ReactNode } from 'react';
import { Drawer } from 'antd';
import { useDialogTabWrap, useRestoreFocus } from '../hooks/useDialogFocus';

export interface LariDrawerProps {
  title: string;
  onClose: () => void;
  children: ReactNode;
  width?: number | string;
  footer?: ReactNode;
  open?: boolean;
}

/**
 * New capability, no current equivalent in the codebase. First
 * intended consumer is RagAdminPanel.tsx's document editor —
 * kept minimal here since there's no existing markup/prop-shape to match.
 */
export function LariDrawer({ title, onClose, children, width = 480, footer, open = true }: LariDrawerProps) {
  useDialogTabWrap();
  useRestoreFocus();
  // antd v6 exposes the same arbitrary number/string sizing through `size`.
  // Keep `width` in Lari's public contract because it is the meaningful
  // domain prop for callers such as RagAdminPanel's document editor.
  return (
    <Drawer title={title} open={open} onClose={onClose} size={width} footer={footer} closable={{ placement: 'end' }} destroyOnHidden>
      {children}
    </Drawer>
  );
}
