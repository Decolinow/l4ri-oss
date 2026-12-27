export { LariApplication } from './LariApplication';
export { coreFrontendModules, createCoreFrontendModuleRegistry } from './frontend/coreFrontendModules';
export { adminFrontendModule, coreFrontendModule } from './frontend/coreFrontendModules';
export type { LariFrontendModule, LariKnowledgeScopeSource } from './frontend/frontendContracts';
export { setBudgetUsdToBrlRate } from '../features/admin-budgets/budgetMoney';
export { registerUsdToBrlLoader, setUsdToBrlRate, useUsdToBrlRate } from '../utils/reais';
