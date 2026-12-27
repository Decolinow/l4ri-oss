import React from 'react';
import { ToolArgumentsView, type ToolArgumentsViewProps } from '../tool-arguments/ToolArgumentsView';

/**
 * What a person approves: every argument of the call, with every value of every nested object and list, visible without opening
 * anything. A list of items is never shortened to their names, so an amount or an address cannot hide behind one.
 */
export function ApprovalSummary(props: ToolArgumentsViewProps) {
  return <ToolArgumentsView {...props} expanded />;
}
