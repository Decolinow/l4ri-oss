// READ-ONLY preview of the first retention sweep (Runs:Retention, 180 days by default) on MongoDB.
// It counts only: no write, and no message, run or event content is returned.
// Run with mongosh against the application database; see docs/upgrading.md.
// The sweep also keeps a conversation with an active or recent run, so it can remove fewer than counted here.
// Assumes no Runs:Retention:Tenants overrides. Set DAYS below if RetentionDays differs.
const DAYS = 180;
const cutoff = new Date(Date.now() - DAYS * 864e5);
const count = (name, filter) => db.getCollection(name).countDocuments(filter);
const uuid = id => id.toString('hex').replace(/^(.{8})(.{4})(.{4})(.{4})/, '$1-$2-$3-$4-');

// Conversations: unpinned, created and last written before the cutoff, of a tenant in the catalog.
const expired = db.chat_sessions.aggregate([
  { $match: { PinnedAt: null, 'CreatedAt.DateTime': { $lt: cutoff } } },
  { $lookup: { from: 'tenants', localField: 'TenantId', foreignField: '_id', pipeline: [{ $project: { _id: 1 } }], as: 'tenant' } },
  { $match: { tenant: { $ne: [] } } },
  { $lookup: {
      from: 'chat_messages', localField: '_id', foreignField: 'SessionId', as: 'recent',
      let: { t: '$TenantId' },
      pipeline: [
        { $match: { $expr: { $eq: ['$TenantId', '$$t'] }, 'CreatedAt.DateTime': { $gte: cutoff } } },
        { $limit: 1 }, { $project: { _id: 1 } }] } },
  { $match: { recent: [] } },
  { $project: { TenantId: 1 } }
], { allowDiskUse: true }).toArray();

// Runs: finished before the cutoff, plus every run of an expired conversation and its delegated children.
const runFilters = [
  { State: { $in: [4, 5, 6, 7] }, 'CompletedAt.DateTime': { $lt: cutoff } },
  { State: { $in: [4, 5, 6, 7] }, CompletedAt: null, 'CreatedAt.DateTime': { $lt: cutoff } }];
const eventFilters = [{ 'Timestamp.DateTime': { $lt: cutoff } }];
let messages = 0;
const byTenant = {};
for (const s of expired) (byTenant[s.TenantId] ||= []).push(s._id);
for (const [tenant, ids] of Object.entries(byTenant)) {
  messages += count('chat_messages', { TenantId: tenant, SessionId: { $in: ids } });
  const keys = ids.map(uuid);
  const own = db.agent_runs.find({ TenantId: tenant, SessionId: { $in: keys } }, { _id: 1 }).toArray().map(r => r._id);
  runFilters.push({ TenantId: tenant, SessionId: { $in: keys } });
  if (own.length) runFilters.push({ TenantId: tenant, ParentRunId: { $in: own } });
  const roots = db.agent_run_events.aggregate([
    { $match: { TenantId: tenant, SessionId: { $in: keys } } }, { $group: { _id: '$RootRunId' } }
  ], { allowDiskUse: true }).toArray().map(r => r._id);
  eventFilters.push({ TenantId: tenant, SessionId: { $in: keys } });
  if (roots.length) eventFilters.push({ TenantId: tenant, RootRunId: { $in: roots } });
}

print(`cutoff (${DAYS} days): ${cutoff.toISOString()}`);
for (const [tenant, ids] of Object.entries(byTenant)) print(`  tenant ${tenant}: ${ids.length} conversations`);
print(`conversations: ${expired.length} of ${count('chat_sessions', {})} (pinned kept: ${count('chat_sessions', { PinnedAt: { $ne: null } })})`);
print(`chat messages: ${messages} of ${count('chat_messages', {})}`);
print(`runs: ${count('agent_runs', { $or: runFilters })} of ${count('agent_runs', {})}`);
print(`run events: ${count('agent_run_events', { $or: eventFilters })} of ${count('agent_run_events', {})}`);
