import type { LariMessages } from '..';

/** Refusals of the server that the screens translate, keyed by its own words. */
export const ptBrServerRefusals: LariMessages = {
  'This provider is not enabled for your tenant.': 'Este provedor não está ligado para a sua organização.',
  'This provider is not enabled for your organization.': 'Este provedor não está ligado para a sua organização.',
  'One or more delegation agents do not exist.': 'Um ou mais agentes da delegação não existem.',
  'One or more delegation agents do not exist, or the agent delegates to itself.': 'Um ou mais agentes da delegação não existem, ou o agente delega para ele mesmo.',
  'One or more delegation agents do not exist in this tenant.': 'Um ou mais agentes da delegação não existem.',
  'One or more delegation agents do not exist in this tenant, or the agent was referenced as its own delegation target.': 'Um ou mais agentes da delegação não existem, ou o agente delega para ele mesmo.',
};
