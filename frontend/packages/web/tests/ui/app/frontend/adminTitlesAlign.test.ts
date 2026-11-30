import { describe, expect, test } from 'vitest';
import { adminFrontendModule } from '../../../../dist/app/frontend/adminFrontendModule.js';
import {
  ADMIN_ROUTE_TO_TAB,
  ADMIN_TAB_TITLES,
  adminRouteTitle,
} from '../../../../dist/app/frontend/adminFrontendRouteManifest.js';

describe('admin screen names', () => {
  test('every navigation entry of an admin route is labelled with the title of that route', () => {
    const entries = (adminFrontendModule.navigation ?? []).filter((entry) => entry.routeId in ADMIN_ROUTE_TO_TAB);
    expect(entries.length).toBeGreaterThanOrEqual(16);
    for (const entry of entries) {
      expect(entry.label, entry.routeId).toBe(adminRouteTitle(entry.routeId as keyof typeof ADMIN_ROUTE_TO_TAB));
    }
  });

  test('every tab has one title and none is a long form of its menu name', () => {
    for (const tab of Object.values(ADMIN_ROUTE_TO_TAB)) {
      expect(ADMIN_TAB_TITLES[tab]).toBeTruthy();
      expect(ADMIN_TAB_TITLES[tab].split(' ').length).toBeLessThanOrEqual(2);
    }
  });
});
