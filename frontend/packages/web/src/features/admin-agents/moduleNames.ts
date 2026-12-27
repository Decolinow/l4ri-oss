import { msg, t } from '../../i18n';

/** Module names as people know them, by the technical name without separators. */
const MODULE_NAMES: Record<string, string> = {
  chatmedia: msg('Chat images and videos'),
  crm: msg('CRM'),
  darkchannel: msg('Video studio'),
  financial: msg('Finance'),
  fraud: msg('Fraud'),
  marketing: msg('Marketing'),
  sales: msg('Sales Intelligence'),
  brands: msg('Brands'),
  dataacquisition: msg('Company research'),
  socialintelligence: msg('Social listening'),
  guardrails: msg('Safety checks'),
  evals: msg('Agent evals'),
};

/** The translated name of a module; a module not listed keeps the name it was given. */
export function moduleLabel(moduleName: string, fallback: string): string {
  const known = MODULE_NAMES[moduleName.replace(/[^a-z0-9]/gi, '').toLowerCase()];
  return known ? t(known) : t(fallback);
}
