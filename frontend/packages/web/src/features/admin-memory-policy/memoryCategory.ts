import { msg, t } from '../../i18n';

/** The categories the memory tools suggest; a category somebody else wrote is shown as written. */
const CATEGORIES: Record<string, string> = {
  general: msg('General'),
  preference: msg('Preference'),
  constraint: msg('Constraint'),
  decision: msg('Decision'),
  project: msg('Project'),
  personal_context: msg('Personal context'),
  customer: msg('Customer'),
};

export const memoryCategoryLabel = (category: string): string => {
  const known = CATEGORIES[category.trim().toLowerCase()];
  return known ? t(known) : category;
};
