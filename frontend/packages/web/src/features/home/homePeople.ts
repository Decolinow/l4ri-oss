import type { ReactNode } from 'react';
import type { useApiRequest } from '../../hooks/useApiRequest';

/** What a host that knows who lives in the house adds to the Smart home page. */
export interface HomePeople {
  /** The People tab. */
  render: () => ReactNode;
  /** The ids of the people who have a profile in the house; only they can be given devices of their own. */
  memberIds: (request: ReturnType<typeof useApiRequest>) => Promise<readonly string[]>;
}

let registered: HomePeople | undefined;

export function registerHomePeople(people: HomePeople | undefined): void {
  registered = people;
}

export const homePeople = (): HomePeople | undefined => registered;
