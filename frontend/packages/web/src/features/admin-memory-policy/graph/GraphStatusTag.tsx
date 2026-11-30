import type { ReactNode } from 'react';
import { LariStatusTag } from '../../../design-system/components/LariStatusTag';
import type { LariStatusTone } from '../../../utils/labels';

/** A graph state tag (denied, checked, waiting, failed): the text is shown as given, the tone comes from the state. */
export function GraphStatusTag({ text, tone }: { text: string; tone: LariStatusTone; children?: ReactNode }) {
  return <LariStatusTag status={text} tone={tone} labels={{ [text]: text }} />;
}
