# Agent editor

The Edit agent and New agent dialog of Knowledge & AI > Agents (`/admin/agents`). The source is in [`features/admin-agents`](../../frontend/packages/web/src/features/admin-agents/AgentsTab.tsx). This page describes how the dialog is laid out and why; the fields and the API paths are in the [administration page](administration.md) and the [form layout system](forms.md).

## Layout

The dialog has a fixed header, a scrolling body and a fixed footer. Cancel, Save agent, Delete (or Reset to default for a host-defined agent) and the unsaved-changes mark are always in view, however long the form is.

The body has two columns on a wide dialog: a section navigation on the left and the form on the right. Below 900 px the navigation becomes a strip of chips above the form that scrolls sideways and keeps the chip of the visible section in view. Below 576 px the dialog takes the whole screen and the buttons and chips this dialog adds are at least 44 px high (the shared inputs keep the control height of the density).

When an agent is edited, every section is mounted in one scrolling body, so the navigation scrolls to a section and marks the one in view; it does not hide the others behind tabs. A new agent is filled in [three steps](#new-agent) instead.

| Section | Holds |
| --- | --- |
| Identity and model | Name, execution type, provider and model (or profile and connection for a CLI agent), description, tags, the Agent active switch |
| Instructions | System prompt |
| Model settings (not for a CLI agent) | Model parameters, Reasoning, Provider settings for this agent, Response schema |
| Tools and skills | Tools grouped by module, Skills, Hooks |
| Knowledge and memory | Knowledge collections, RAG and memory policies |
| Delegation | Delegation mode and Delegation targets |
| Governance and security | Risk level, manual approval, access profiles |

A section with several parts has a heading of its own (16 px) and the parts keep their 14 px titles. A section that is one part lets that part's title be the heading, so the two look the same.

## New agent

The New agent dialog has a step list instead of the section list. A step shows only its own sections; all of them stay mounted, so going back and forth keeps what was typed.

| Step | Holds |
| --- | --- |
| 1. Basics | Start from an existing agent, Identity and model, Instructions |
| 2. Tools and skills | Tools grouped by module, Skills |
| 3. Advanced | Model settings, Hooks, Knowledge and memory, Delegation (with the summary line), Governance and security |

**Next** and **Back** move one step and any step can be opened from the list. **Save agent** is available as soon as the required fields are filled; the footer names the ones that are missing.

**Start from an existing agent** copies another agent's settings into the draft: instructions, model, tools, skills, knowledge, delegation, governance, hooks and the response schema. The name stays what the person typed and the new agent starts active. Choosing again (or going back to Blank agent) asks first when something was typed or changed.

## The summary line

The top of the dialog is one summary, not a banner (a new agent shows it on the Advanced step, above Delegation). For a host-defined agent it reads, for example:

> Defined by the host, customized for this tenant · Root orchestrator · first-level route · can delegate to 47 agents

Below it are up to three disclosures:

- **Show delegation targets (N)** opens a searchable list of the names, capped in height. The summary never prints the names inline, so a host with sixty agents does not push the form off the screen.
- **Show delegated by (N)** does the same for the agents that delegate to this one.
- **What does this mean?** opens a short explanation, one idea per line, at most about 70 characters. For a host-defined agent it says that the host sets the defaults, that changes are saved for this tenant only, that unchanged fields keep following the host, that Reset to default erases the changes and that the agent is disabled rather than deleted.

A plain tenant agent shows only the first line (its hierarchy role and how many agents it delegates to). A new agent shows what leaving Delegation targets empty means.

## Permission names

Each tool group names the permissions its tools need the way the access profile editor does (`Use tools`, not `lari.tools.execute`). A permission a module contributed uses the label of the permission catalogue when the person may read it, otherwise its id read as words.

## Long lists

`AgentNameList` shows the first eight names as chips and `+N more`. Opening it shows a search box (from nine names), a count (`12 of 47` while filtering) and the chips in a scrolling area about 11 rem high. It is used by the summary, by the selected delegation targets under their picker, and by the read-only view of a shared agent. The pickers themselves (delegation targets, tools, skills, knowledge collections, access profiles, tags) stay searchable multi-selects; the delegation field adds a "N of M selected." count in its hint.

A long "Host default:" hint under a customized field keeps the first names and the count (`a, b, c and 41 more`), and the roles sentence under Access profiles does the same.

## Host-defined fields

The name of a host-defined agent is read-only. It shows a lock inside the field, a dashed border with a tinted background, and a `from host` tag with the sentence "The name cannot be changed." under it, so it does not look merely disabled. A customized field still shows "Host default: ..." with Use host default, and the footer's Reset to default is enabled only when something is customized.

## Validation and unsaved changes

Name, Description and Provider show an inline message after the person leaves the empty field (for example "Enter a name."); until then the footer says `Required: ...` and Save agent stays disabled.

The dialog compares the form with what it opened with. A pristine form closes at once on Escape, the close icon, the backdrop or Cancel. After a change the footer shows `Unsaved changes` and each of those asks "Discard changes?" with Keep editing and Discard changes (the shared `useLariConfirm`). Focus stays inside the dialog (Tab wraps) and returns to the opener on close, as in the other shared dialogs.

## Channels and reply language

Each agent chooses the channels it serves: web, WhatsApp, Alexa and API, all on by default (stored as `disabledChannels`; the admin API keeps the stored list when the member is omitted). It also has a reply language (`replyLanguage`, Portuguese by default). A language the person picked in their [preferences](preferences.md) comes first; a reply in another language is only logged, not blocked.

## Run limits, history, test and memory

- **Run limits.** Tool calls (1 to 100), seconds per run (10 to 3600), cost per run in US$ (0.01 to 100) and delegation depth (0 to 10) are set for the organization (needs `lari.system.configure`) and, optionally, per agent. An empty value follows the next level: the agent, then the organization, then the host, and the field shows the value in force and where it comes from. The organization's limits (also the time of a tool call) are the ceiling of its agents: an agent may set a lower value, saving a higher one is refused and a run uses the lower of the two, stored agents and per-tool limits included. The task budget is under technical details.
- **Host panel.** A host adds its own content to the editor of a saved agent with `registerAgentEditorPanel` from `@lari/web`, called before rendering.
- **Validation.** A value out of range stays as typed and the field says why. The server refuses oversized names, descriptions and prompts, unknown models, roles and access profiles. Media-only providers are not offered as an agent's model.
- **History.** The newest 50 saved versions of a tenant agent, with who saved, when and which fields changed; restoring saves a copy as the newest version. Host-defined agents have none.
- **Test.** Runs the saved agent from the editor.
- **Memory.** An agent follows the organization's memory settings or has its own: automatic injection, minimum score, memories per search, weight of importance and days its memories are kept.
- **Audit.** Creating, changing and deleting an agent is recorded in the security audit.

The routes are in the [API reference](../api/index.md).

## Tests and scripts

- `tests/ui/features/admin-agents/AgentEditorLayout.test.tsx`: the summary with 0, 1 and 60 targets, the searchable list, the section navigation and groups, the footer outside the scrolling body, the unsaved-changes prompt and the inline validation.
- The older agent editor tests (`AgentsTab*.test.tsx`) keep their labels: Name, Provider, Model, Description, System prompt, Delegation targets, Access profiles and the section titles are unchanged.
- The UI suite step "the agent editor has Access profiles (optional)" needs no change. The screenshot scenes find a section by its heading (`scrollModalTo` in `scripts/screenshots/scenes-b.mjs`), because the navigation repeats the section names.
- The screenshots of the editor in the [gallery](screenshots.md) predate this layout and are retaken separately.
