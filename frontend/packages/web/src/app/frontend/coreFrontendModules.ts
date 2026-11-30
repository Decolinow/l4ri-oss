import type { LariFrontendModule } from './frontendContracts';
import { adminFrontendModule } from './adminFrontendModule';
import { coreFrontendModule } from './coreFrontendModule';
import { FrontendModuleRegistry } from './frontendModuleRegistry';

export { adminFrontendModule, coreFrontendModule };

/** Modules included in the community frontend distribution. */
export const coreFrontendModules: readonly LariFrontendModule[] = [
  coreFrontendModule,
  adminFrontendModule,
];

export function createCoreFrontendModuleRegistry(): FrontendModuleRegistry {
  return new FrontendModuleRegistry(coreFrontendModules);
}
