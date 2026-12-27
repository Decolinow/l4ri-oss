import { describe, expect, it } from 'vitest';
import { coreFrontendModule } from '../../../../dist/app/frontend/coreFrontendModule.js';

const sees = (permissions: string[], voiceLinking = false) => {
  const context = { roles: [], permissions, featureFlags: { 'alexa.voiceLinking': voiceLinking } } as never;
  return [
    coreFrontendModule.routes.find((route) => route.id === 'alexa')!.visibleWhen!(context),
    coreFrontendModule.navigation.find((item) => item.id === 'alexa-nav')!.visibleWhen!(context),
  ];
};

describe('the Alexa settings', () => {
  it('are not offered to a person who only reads and chats', () => {
    expect(sees(['lari.runs.execute'])).toEqual([false, false]);
  });

  it('are in the menu of a person who can use tools only where voice linking is on', () => {
    expect(sees(['lari.tools.execute'])).toEqual([true, false]);
    expect(sees(['lari.tools.execute'], true)).toEqual([true, true]);
    expect(sees(['lari.runs.execute'], true)).toEqual([false, false]);
  });

  it('are always in the menu of who manages channels, to set the skill up', () => {
    expect(sees(['lari.channels.manage'])).toEqual([true, true]);
  });
});
