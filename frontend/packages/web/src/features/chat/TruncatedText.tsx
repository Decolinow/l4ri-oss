import React, { useRef, useState } from 'react';
import { Tooltip } from 'antd';

/**
 * One line of text that is cut with an ellipsis by CSS. The full text opens as a tooltip, but only when the line is really cut:
 * a short title never gets a tooltip that repeats it.
 */
export function TruncatedText({ text, className }: { text: string; className?: string }) {
  const ref = useRef<HTMLSpanElement>(null);
  const [truncated, setTruncated] = useState(false);
  const measure = () => {
    const element = ref.current;
    setTruncated(Boolean(element && element.scrollWidth > element.clientWidth));
  };
  return (
    <Tooltip title={truncated ? text : undefined} placement="right" mouseEnterDelay={0.4}>
      <span ref={ref} className={className} onMouseEnter={measure} onFocus={measure}>{text}</span>
    </Tooltip>
  );
}
