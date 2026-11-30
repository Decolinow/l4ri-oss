// Stand-in for the package AuthContext (swapped in by vite.config.ts) so the real application chrome
// (header, user menu, theme toggle) and the chat screen can render without a backend.
// `apiFetch` answers the few chat endpoints with synthetic data; the chat gallery sections read it.

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const sessions = [
  { id: 'chat-1', title: 'Quarterly report outline', createdAt: '2026-11-20T10:00:00Z' },
  { id: 'chat-2', title: 'Why does the nightly import skip rows whose identifier contains a trailing space in the source file?', createdAt: '2026-11-19T10:00:00Z' },
  { id: 'chat-3', title: 'Release checklist', createdAt: '2026-11-18T10:00:00Z' },
  { id: 'chat-4', title: 'Onboarding questions', createdAt: '2026-11-17T10:00:00Z' },
];

const agents = [
  { id: 'default', name: 'Default Agent', description: '', isDefault: true, resolvedProvider: { source: 'automatic', provider: 'demo', displayName: 'Demo provider', model: 'demo-model' } },
  { id: 'docs', name: 'Documentation assistant', description: '', isDefault: false },
  { id: 'ops', name: 'Operations assistant', description: '', isDefault: false },
];

const history = [
  { id: 'm1', role: 'user', content: 'Can you outline the sections of the quarterly report and say which numbers each one needs?', createdAt: '2026-11-20T10:00:00Z' },
  {
    id: 'm2', role: 'assistant', createdAt: '2026-11-20T10:00:08Z',
    content: 'Here is a structure that keeps the report short:\n\n1. **Summary**: three sentences and the headline figure.\n2. **Usage**: runs per day, active users, the busiest agent.\n3. **Cost**: spend against the budget, split by provider.\n4. **Risks**: open approvals and failed runs.\n\nTell me which period to use and I will list the exact queries.',
  },
  { id: 'm3', role: 'user', content: 'Use the last full month.', createdAt: '2026-11-20T10:01:00Z' },
  { id: 'm4', role: 'assistant', content: 'Understood: the last full month is October 2026. I will prepare the queries for that range.', createdAt: '2026-11-20T10:01:05Z' },
];

export async function mockApiFetch(path: string): Promise<Response> {
  const empty = typeof window !== 'undefined' && window.location.hash.includes('layout-chat-empty');
  if (path.startsWith('/api/lari/Sessions') && path.endsWith('/history/events')) return json([]);
  if (path.startsWith('/api/lari/Sessions') && path.endsWith('/history')) return json(history);
  if (path.startsWith('/api/lari/Sessions')) return json(empty ? [] : sessions);
  if (path.startsWith('/api/lari/agents')) return json(agents);
  return json({}, 404);
}

export function useAuth() {
  return {
    profile: { displayName: 'Ada Admin', userName: 'ada.admin', email: 'ada@example.test', tenantId: 'demo-tenant', roles: [], permissions: [] },
    accessToken: null,
    logout: async () => {},
    expireSession: () => {},
    apiFetch: mockApiFetch,
  } as any;
}
export function AuthProvider({ children }: any) { return children; }
