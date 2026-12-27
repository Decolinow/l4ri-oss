import type { ReactNode } from 'react';
import type { useApiRequest } from '../../hooks/useApiRequest';

/** What a host adds to the second step of "New user", for example the role of the person in the house. */
export interface NewPersonExtension<TValue = unknown> {
  initial: TValue;
  render: (value: TValue, onChange: (value: TValue) => void) => ReactNode;
  /** Runs after the account exists. Answers what could not be saved, in words the administrator reads; empty when all was. */
  save: (userId: string, value: TValue, request: ReturnType<typeof useApiRequest>) => Promise<readonly string[]>;
}

let registered: NewPersonExtension | undefined;

export function registerNewPersonExtension<TValue>(extension: NewPersonExtension<TValue> | undefined): void {
  registered = extension as NewPersonExtension | undefined;
}

export const newPersonExtension = (): NewPersonExtension | undefined => registered;
