← [Skills](index.md)

# Skills stay active for the whole conversation

A skill read with `read_skill` stays active for the rest of the **conversation** (the chat session), not only for the run that read it. The next turn of the same session starts with the skill's tools already in the tool list and does not have to call `read_skill` again. This page is the design: what is stored, where, how it is restored and revalidated, and what it does to events, delegation, thinking models and the prompt cache.

## Decisions

### 1. Where the activation lives: on the chat session

The conversation-level record is an ordered list on the chat session, `ChatSession.ActiveSkills`. Each entry holds the agent id, the skill key, the skill version and the owning tenant of the resolved definition (empty for a shared one), and the activation time. The position in the list is the order of first activation.

Why the session and not something else:

- **Survives restarts and works on every replica and provider.** The session is already persisted by `IChatSessionStore` in memory, MongoDB and PostgreSQL (both persistent stores keep the session as one document, so the new member needs no table and no migration; a session written before this change reads as an empty list). A replica that serves the next turn reads the same record.
- **Not the message history.** `IChatMessageStore.GetHistoryAsync` returns a window of the newest messages and the context compactor drops old ones, so a `read_skill` call that scrolled out of the window would silently deactivate the skill.
- **Not the run events.** The event store can list a session's events (`IAgentRunEventStore.GetBySessionAsync`), but the log is not state: the cap has to be checked atomically at the moment of activation, a dropped skill has to be pruned (a removal is not something the append-only log can express without a second event type and a fold on every run), and the retention of the log is configured separately from the life of a conversation. Rebuilding the list would mean scanning the session's events at the start of every run.
- **Not `Metadata` plus `UpsertAsync`.** A whole-document replace can lose a concurrent `IncrementUsageAsync` of the usage totals. The new port methods are atomic, like `RenameAsync`.
- **No blob store, no new table, no new provider-specific infrastructure.** The three providers implement two methods on the existing port (`ActivateSkillAsync`, `RemoveActiveSkillsAsync`), as default interface members with a read-modify-write fallback, so a host store that does not override them still works, without the atomicity. Contract tests run the same cases on the three stores.
- **`ISkillActivationStore` is unchanged.** It stays the per-run record (and the Redis adapter stays valid for paused runs). `read_skill` writes both: the run record, and the session record when the run belongs to a session. A run without a session (a one-off run, a delegated child) behaves as before.

### 2. Who may restore

- Only a run of the **same session**: the record is read by session id and tenant. Another session never sees the activation.
- Only for a session of the **same user**: the runtime already refuses a run whose request user differs from the session's user; the restore step checks it again and restores nothing otherwise.
- Only for the **same agent**: an entry carries the agent id, and bindings are per agent. A session run with another agent neither restores nor prunes the first agent's entries.

### 3. How activations are restored at the start of each run

Before the first model request the runtime reads the session's active skills for the running agent and **revalidates** each one. The tool list is built once from the result, so a restored skill's tools are part of the tool list of the **first request** of the run.

- **Order.** Tools are appended in the order of first activation, after the agent's own tools, `search_skills` and `read_skill`. The activated tools are placed at the **end of the tool list**, after the delegation and background-action tools too, because that is where `AppendOnlyTools` put them during the run that activated them. So the tool list at the start of turn N+1 is the tool list at the end of turn N, byte for byte, and the provider's prompt-cache prefix (tools, system, messages) stays stable across turns. A test compares the two sequences.
- **Revalidation, every run.** An entry is **not** restored when: the agent has no enabled binding for the key any more; the skill does not exist or is disabled; its version, or the tenant that owns the resolved definition (a tenant override of a shared skill), differs from what was stored; or the run's user is not the session's user. Dropped entries are removed from the session record (re-enabling the binding later needs a fresh `read_skill`) and are listed, with the reason, in the restore event. Nothing is thrown at the user.
- **Narrowing, never widening.** The granted tools are recomputed from the current catalog and binding: `AllowedTools`, narrowed by the binding's `ToolOverride` when it is not empty. Every tool still goes through the normal descriptor resolution and exposure checks (module, role, permission, approval, risk). A tool that is no longer allowed is simply not offered; it is listed under `unavailableToolNames` of the restore event.
- **Instructions are not restored.** Only the tool grant is. The instructions of the skill are in the conversation history of the turn that read it; when the history window or a summary no longer holds them, the model can call `read_skill` again. That call is idempotent: it returns the instructions and does not change the tool list.

### 4. Cap

At most `RuntimeLimits.MaxActiveSkillsPerConversation` (default 8, configurable in `Runtime:Limits`) skills are active in one conversation. The store enforces it atomically when it records an activation. Over the cap `read_skill` returns a clear refusal ("This conversation already has N active skills ... ") instead of the instructions, no `SkillActivated` event is published, and nothing changes in the tool list. Re-reading an already active skill is never refused. A limit of 0 turns conversation-level activation off for new activations (a skill then lasts for the run, as before).

### 5. Delegation

A delegated child agent has no chat session of its own (its `SessionId` is empty; the parent's session is only a workspace and usage reference). The child therefore neither restores nor records conversation activations: **it does not inherit the parent's activated skills**, exactly as before this change. It can read its own skills for its own run. The parent's record is not changed by a child run.

### 6. Events

- `SkillActivated` is published when `read_skill` activates a skill, as before. Its data is unchanged (`skillKey`, `grantedToolNames`). A refused read (cap, not bound) publishes none.
- New `SkillRestored`, appended at the end of `AgentRunEventType` (stored values are numeric), published once at the start of a run that restored or dropped at least one activation, before the first model call; not again when a paused run resumes. Data: `restored` (`skillKey`, `version`, `grantedToolNames`, `unavailableToolNames`) and `dropped` (`skillKey`, `reason`: `binding-removed` (removed or disabled), `skill-missing`, `skill-disabled`, `version-changed`, `owner-changed`). A run that restores nothing publishes nothing, so the trace of a conversation without skills is unchanged. Consumers that do not know the new type ignore it.
- Existing event contracts do not change.

### 7. Thinking models

Restored tools are in the tool list from the first request of the run, before any signed reasoning exists in that run's prompt. There is no mid-run change of the tool list and no `ThinkingReplay.Reset` for a restored skill. A skill read **during** a run still appends its tools mid-run as before and still clears signed thinking payloads (`docs/skills/prompt-caching.md`). The tool list at the start of a turn equals the one at the end of the previous turn, so the prefix of reasoning signed *after* the activation is unchanged. Reasoning signed earlier in the activating turn was signed against the shorter list (the stored record keeps the signed payload), so on a run that restores or drops skills the runtime clears the signed payloads of the history it loads (`ThinkingReplay.Reset`, once, before the first request; only the readable text of the reasoning stays), exactly as it does after a compaction. The client's one-time retry without the thinking blocks remains the safety net, and `lari.anthropic.thinking_blocks_dropped` is expected to stay at zero. Not confirmed against the live API.

### 8. Cache effect

Before: every turn after an activation turn started without the skill's tools, so a model that needed them re-read the skill and paid the tools-block miss again. Now: the activation call of turn N is the only miss; turns N+1 onwards start from the same tools block and read the cache from their first call (given the usual prompt-cache conditions). The conversation pays one miss per *new* skill, not one per turn. Removing a skill (binding disabled, version bump) changes the tools block once, at the start of the next run.

### 9. Verification

- `Lari.AI.Runtime.Tests` (`ConversationSkillActivationTests`): the activation survives into the next run of the same session without a new `read_skill`; another session, another user and a run without a session do not see it; a disabled or removed binding, a disabled or missing skill, a new version and a new owner drop it with the right reason and prune it from the session; the cap and the refusal (no `SkillActivated`, tool list unchanged); the order of first activation and the equality of the tool list at the end of a turn with the one at the start of the next; `ToolOverride` narrowing and a permission the user lacks after a restore; a delegated child neither reads nor writes the parent's record.
- `Lari.AI.ContractTests` (`ChatStoreContractTests`, run against the in-memory, MongoDB and PostgreSQL stores): order, idempotency, limit, tenant isolation, concurrent usage increment, removal, and a session stored without the member.
- Real tests (need a live host and a real model): `skills.mid-conversation-tools`, `-thinking` and `-cache` assert the restored turn ([prompt cache](prompt-caching.md)).

### 10. Known limits

- The cap is per conversation, counted over all agents that ran in it; entries of an agent that is no longer used are only pruned when that agent runs again or the conversation ends.
- A custom `IChatSessionStore` that does not override the two new methods gets the read-modify-write fallback; two simultaneous first activations in one session can then lose one of them (it would have to be read again).
- The CLI bridge lists the restored skill tools too (same resolver) but does not revalidate-and-prune or publish `SkillRestored`; a stale entry is skipped by the resolver and pruned by the next model-loop run.
- A session id that has no stored session record (a host that never created it) falls back to run-only activation.
- An agent with no skill bindings does not restore or prune anything; its entries stay until it has bindings again.
- Re-reading an active skill publishes `SkillActivated` again, as before this change.
