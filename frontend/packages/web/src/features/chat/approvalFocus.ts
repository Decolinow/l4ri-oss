const composer = () => document.querySelector<HTMLTextAreaElement>('textarea.composer__input');

/** Whether the focus may move to a new decision: it is nowhere, or in an empty message box. Never while the person types. */
export function focusIsFree(): boolean {
  const active = document.activeElement;
  return !active || active === document.body || (active === composer() && !composer()?.value);
}

/** After a decision removed the control that had the focus: the next thing to do is to write. */
export function focusComposerIfLost(): void {
  if (!document.activeElement || document.activeElement === document.body) composer()?.focus();
}
