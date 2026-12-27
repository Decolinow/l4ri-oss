import type React from 'react';
import { WhatsAppSimulatorTab as SimulatorTab } from './simulator';
import type { WhatsAppSettings } from './types';

export interface WhatsAppSimulatorTabProps {
  settings: WhatsAppSettings;
  onNotice: (message: string) => void;
  onError: (message: string | null) => void;
}

/**
 * The Simulator tab (`./simulator/*`) plugs in here: assign its component. While null the tab is not offered; when set
 * it shows only in simulator mode to people who may use the simulator.
 */
export const WhatsAppSimulatorTab: React.ComponentType<WhatsAppSimulatorTabProps> | null = SimulatorTab;
