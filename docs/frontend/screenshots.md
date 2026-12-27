← [Frontend](index.md) · [Documentation home](../README.md)

# Screenshot gallery

This page shows what the community web application looks like and what each screen offers, so you can judge the system without installing it. The screens come from the reference host ([`frontend/apps/oss-web`](../../frontend/apps/oss-web/src/main.tsx)) running the shared [`@lari/web`](../../frontend/packages/web/README.md) shell against the community API in `Lari/Lari.AI.Api`. There are 154 images, numbered in navigation order and named `NN-area-screen.png` in [`docs/screenshots/ui`](../screenshots/ui/).

- [How the screenshots were made](#how-the-screenshots-were-made) · [Screenshot script](#screenshot-script)
- [Navigation map](#navigation-map)
- [Access and loading](#access-and-loading) · [Chat](#chat) · [Knowledge & AI](#knowledge--ai) · [Administration](#administration) · [Platform setup](#platform-setup) · [Governance](#governance) · [Header, account and preferences](#header-account-and-preferences) · [Sidebar, responsive layout and dark theme](#sidebar-responsive-layout-and-dark-theme) · [Dashboards in Grafana](#dashboards-in-grafana)

## How the screenshots were made

- **Host and build.** Every image is taken from the production build of the reference host (`frontend/apps/oss-web`, the web image of the community stack) in headless Chrome driven by Playwright, at 1440 pixels wide (the window as tall as the page, up to a limit), at phone (390 px) and tablet (820 px) widths where the name says so, and in the dark theme where it says so. Each PNG is palette-optimized to stay under about 250 KB.
- **A running stack with data.** The screens that are not listed under **Two sources** below come from the community stack (web on port 3000, API on port 8080) with MongoDB, Redis, Qdrant, Neo4j, Loki and Prometheus, real chat and embedding providers and a small safety budget. The replies are model answers, the traces are traces of real runs, the documents are embedded by a provider and the graph is filled by entity extraction. Provider keys are write-only and no image shows or types one.
- **Names.** The demo base data of the real tests keeps technical names (a `lari-demo-` prefix and `fixture:` markers). The harness replaces them in the page text before every capture (`display-names.mjs`), so the pictures show names such as Support Triage or Product Docs; the stack itself is not renamed. The analytics pictures come from a separate tenant, Northwind Outfitters (`live-usage.mjs`), so that the ledger of the main tenant is not touched.
- **Demo data.** A set of demo agents (including a triage agent that delegates to other agents and an extractor with a response schema), RAG collections built from this documentation with their entity graph, a memory policy, six fictional memories of the demo user with their extracted graph (the script live-memories.mjs, removed again after the capture), API tools and an MCP server, skills and prompts, budgets, and more than a hundred runs with approvals, background actions, delegation, hook events, budget refusals and a large input. Two users exist, the administrator who takes the pictures and a viewer-role user; the administrator's e-mail address is replaced by a test address in the page text before each shot.
- **What the capture does.** The scenes read the live data and change nothing, except a few short chat messages with inexpensive models: a question to the automatic agent, a message to an agent that saves a memory and searches the documentation, a reasoning puzzle, a 30,000-character message (the long-input images), a call of a tool that needs an approval, which is held and left waiting, a request that makes the default agent ask the user two questions, which are then skipped, and one test extraction of a pasted text on the Memory Graph tab (a billed preview that saves nothing). Everything else is a click-through that does not save.
- **Two sources.** The images of the list and table screens (41 of them: Agents, Approvals, Agent Runs, RAG, Memory, Skills, Prompts, Users, Integrations, Storage, Analytics, Tenants, Secrets, Pricing, Placeholders, Budgets, Audit and the access profile list) come from the synthetic demo host: a fictional shop, Northwind Outfitters, made by `scripts/screenshots/seed1.mjs` to `seed8.mjs` on an in-memory API with the offline `local-echo` model, with no real provider, no real data and no credential. Their "Data it needs" column starts with "Synthetic demo host", and their counts and names differ from the live-stack images around them (fewer agents, runs and documents). The other images come from the live stack. Both kinds are taken at the same widths, and the lists of both follow the [adaptive list](adaptive-lists.md) layout (no sideways scrolling).
- **States the live data cannot show.** A few images (the first-access form, the tenant switcher of a multi-tenant host, module dialogs on a keyless host, the duplicate-upload notice and similar states) come from a synthetic host with the offline `local-echo` client; the "Data it needs" column of the [script](#screenshot-script) says which. Animations are frozen mid-cycle (no GIF or video). The images are illustrative snapshots; the source and the [administration screens reference](administration.md) are authoritative.

## Navigation map

The top of the sidebar shows the wordmark and, on a multi-tenant host, the tenant block (a select to switch tenant, or the tenant name when only one is reachable); a single-tenant host shows nothing there. The sidebar groups follow the module registry ([routes and navigation](index.md#module-extension-contract)). The Administration group appears for administrators only, and so do the Knowledge & AI entries (a flat list, no submenu) except Chat, Run history and Approvals, which every signed-in user sees, and Plans, which needs the permission to read plans; Prompt catalog needs the Prompt Catalog module (the graph explorer is not a menu entry: it is the Graph tab of RAG, shown while a graph storage module is enabled); the `Tenants` entry also needs the `lari.tenants.manage` permission; the `RAG` and `Storage` entries also need an enabled `VectorStorage` or `Storage` module.

```mermaid
flowchart TD
    Start([Open the host]) --> Boot{First access?}
    Boot -- "no user exists" --> First["First access<br/>create the administrator"]
    Boot -- "users exist" --> Login["Sign in"]
    First --> Login
    Login --> Chat["/ Chat"]

    Chat --> Trace["/runs/:runId Run trace"]
    Chat --> Runs["/runs Run history"]
    Chat --> Plans["/plans Plans"]
    Runs --> Trace
    Chat --> Appr["/approvals Approvals: Pending, History"]

    Chat --> Admin["Administration (administrators)"]

    subgraph KAI [Knowledge and AI]
        Agents["/admin/agents Agents: Agents, Hierarchy"]
        Runs
        Appr
        Plans
        RAG["/admin/rag RAG"]
        Memory["/admin/memory Memory: Governance, Templates, User memories"]
        Skills["/admin/skills Skills"]
        Prompts["/admin/prompts Prompt catalog"]
    end

    subgraph ADM [Administration]
        Users["/admin/users Users"]
        Integrations["/admin/integrations Integrations"]
        Storage["/admin/storage Storage"]
        Analytics["/admin/analytics Analytics"]
        Setup["Platform setup"]
        Gov["Governance"]
    end

    Setup --> System["/admin System: Settings, Regional, Context, Status"]
    Setup --> Tenants["/admin/tenants Tenants: Tenants, Access"]
    Setup --> Secrets["/admin/secrets Secrets"]
    Setup --> Pricing["/admin/pricing Pricing: Model prices, Overrides, How prices are resolved"]
    Setup --> Placeholders["/admin/placeholders Placeholders"]
    Gov --> Budgets["/admin/budgets Budgets"]
    Gov --> Audit["/admin/security-audit Audit"]
    Gov --> Profiles["/admin/access-profiles Access profiles"]

    Admin --> KAI
    Admin --> ADM
```

## Access and loading

Sign-in, first access and the loading states.

#### 1. First access

![First access screen of a new environment: a centred form (no marketing panel) to create the administrator with username, display name, e-mail and a masked password](../screenshots/ui/01-access-first-access.png)

A new environment with no users shows this form instead of the sign-in. **What you can do here:** create the first administrator with **Create administrator account** (`POST /api/auth/bootstrap`); the account receives the Administrator role and every core permission. See [Authentication and tenancy](../security/index.md).

#### 2. Sign in

![Sign-in screen with the Lari.AI wordmark, a username or e-mail field and a masked password on a single-tenant host](../screenshots/ui/02-access-sign-in.png)

**What you can do here:** sign in with a username or e-mail and password, or with a connected provider when the host enables one, or follow "Create an account" while registration is on. On a multi-tenant host the form also asks for the tenant; the live stack is single-tenant, so the field is absent.

#### 3. Sign in (dark)

![Sign-in screen in the dark theme](../screenshots/ui/03-access-sign-in-dark.png)

The same screen in the dark theme, which the app remembers in the browser (`lari.theme-mode`).

#### 4. Splash on first load (light)

![Light page with the Lari mark centred in the viewport, a thin arc around it and the text Loading Lari.AI below](../screenshots/ui/04-loading-splash-light.png)

**What you can see here:** the pre-React splash that the host page paints from its first bytes, before any JavaScript has run. It follows the system colour scheme and is replaced by the app after at least 250 ms with a short fade. After 15 seconds without an answer it adds "This is taking longer than expected" and a Reload button; if the script bundle fails to load it says so instead of animating forever. The animation is frozen mid-cycle in the picture.

#### 5. Splash on first load (dark)

![Dark page with the Lari mark centred in the viewport, a thin arc around it and the text Loading Lari.AI below](../screenshots/ui/05-loading-splash-dark.png)

**What you can see here:** the same splash for a user who chose the dark theme: it reads the theme the app stored in the browser, so there is no white flash. Taken with a light system colour scheme and the stored dark preference.

#### 6. Page loader in an admin tab

![Skill catalog page with its sidebar and header already shown and the Lari mark with the text Loading skills centred in the content area](../screenshots/ui/06-loading-admin-tab.png)

**What you can see here:** inside the shell only the content area loads, so the loader is centred there and the navigation stays usable. A loader that waits for a lazy page or the bootstrap shows only after 150 ms, so a fast load never flashes; a panel that mounts it while its own request is pending shows it at once. See [Loading experience](index.md#loading-experience).

## Chat

The conversation screen, with tool calls, approvals and long messages.

#### 7. Chat home and agent selector

![Chat home with the agent selector open: Automatic with the default agent, its provider and model, then the demo agents](../screenshots/ui/07-chat-home-agent-selector.png)

**What you can do here:** start a conversation, pick `Automatic` (the default orchestrator, shown with the provider and model it resolves to: "Automatic — DefaultAgent (Anthropic · claude-haiku-5-5)") or one agent you may run (the selector sits in the composer and in the chat settings), attach files, and reopen earlier conversations from the sidebar.

#### 8. Streamed reply

![A chat conversation: a question to the automatic agent, the agent activity (a knowledge search, four steps, complete) and the written answer, with the composer](../screenshots/ui/08-chat-streamed-reply.png)

**What you can do here:** read the answer as it streams, open the agent activity, or follow `View trace` to the full run. This is a real model answer (the default agent searched the documentation collection first); the composer is one box with a single focus ring that grows with the text.

#### 9. Reasoning in progress

![Chat with the agent activity expanded while the model is thinking: a reasoning card marked Live](../screenshots/ui/09-chat-thinking.png)

**What you can do here:** watch the reasoning a model streams before its answer (the Thinking card, marked Live while it arrives) and the status of the run; stop the run with the square button. The reasoning text is produced by the scratch harness: `local-echo` has no reasoning of its own. This image comes from the synthetic host: on the live stack the `Sales Analyst` agent (reasoning effort High) answered a short puzzle without a Thinking card, because its reasoning output is "Not set" and Anthropic then returns no reasoning text.

#### 10. Tool call with an activity label

![Chat with the agent activity expanded, showing a memory save and a knowledge-base search as two completed tool steps, followed by the reply with the value found in the documentation](../screenshots/ui/10-chat-tool-call.png)

**What you can do here:** expand the activity to see each step: the tool name with its friendly label ("Saving a memory", "Searching the knowledge base for ..."), then open a step for its parameters and result, followed by the reply. Tools that need approval pause here until a person decides (see [Approval in the conversation](#11-approval-in-the-conversation)). The memory written here is kept in the memory store of the demo user, as the ones in [Memory: user memories](#35-memory-user-memories) are.

#### 11. Approval in the conversation

![Chat with the activity of the documentation assistant expanded: the echo-endpoint tool call, its empty parameters and the message that the run waits for your approval, with Deny and Approve buttons](../screenshots/ui/11-chat-approval-pending.png)

**What you can do here:** decide an inline approval where it was requested: read what the tool will do (the activity label "Calling the echo endpoint" and its parameters), then `Approve` or `Deny`. The same request waits in [Approvals](#26-approvals-pending). The run in this capture was left waiting on purpose.

#### 12. Continuing after the decision

![The same approval card after Approve: the buttons are disabled and the panel says that the decision is being recorded and the run continues](../screenshots/ui/12-chat-approval-continuing.png)

**What you can do here:** nothing until the run goes on: the card shows "Recording your decision and continuing" while the decision is saved and the run resumes. The state lasts a moment on a real host; the capture held the request to photograph it and never sent it.

#### 13. Long message in the composer

![Composer with a text of about 30,000 characters: a character counter, an approximate token count and the note that the long text is attached as a file for the agent](../screenshots/ui/13-chat-long-input.png)

**What you can do here:** paste or type text of any length: there is no 32,000-character limit. A counter and a note ("Long text is attached as a file for the agent") appear only once the text is long; the agent receives the full text as a file and a short preview.

#### 14. Long message after sending

![A sent message with a Saved as file badge, the size of the file, a preview of the first lines and a Show more link, followed by the agent activity and the answer](../screenshots/ui/14-chat-long-input-sent.png)

**What you can do here:** read the beginning of a long message, open the rest with `Show more`, and see that it was kept as a file (the badge states its size). The agent did not receive the whole text: it searched the saved file with its file tools and answered from the headings it found.

#### 91. Tool result in the chat

![Chat with the knowledge-base search step opened: its parameters and its result as text with real line breaks, under the heading that marks the passages as untrusted document content](../screenshots/ui/91-chat-tool-result.png)

**What you can see here:** a tool result is shown as the tool wrote it: JSON is formatted, and text keeps its real line breaks instead of showing `\n`. Retrieved passages are labelled as untrusted data for the model.

#### 154. A question to the user

![Chat with a run paused to ask the user: the Questions for you card with two questions, their options with a short description and an Other choice, the note that the run is paused, and the Skip and Send answers buttons](../screenshots/ui/154-chat-user-question.png)

**What you can do here:** answer what the agent cannot decide alone: choose an option (or **Other** and write your own) for each question and **Send answers**, or **Skip**. The run stays paused until then, and a new message also skips the question. See [Asking the user during a run](../runtime/user-questions.md).

## Knowledge & AI

The flat Knowledge & AI list of the sidebar: Agents, Agent Runs, Approvals, RAG, Memory, Skills and Prompt catalog. The graph explorer is not a menu entry: it is the Graph tab of RAG.

### Agents

#### 15. Agent catalog

![Agent catalog, Agents tab: the Agents (7) and Delegation hierarchy tabs, the search box, the sort select, the New agent button and the agent list with provider, hierarchy role and status; DefaultAgent carries the tags Defined by the host and Customized](../screenshots/ui/15-agents-list.png)

**What you can do here:** register and manage agents on the **Agents** tab (the number of agents is on the tab): search, sort, create a new one with **New agent**, or open one for editing or deletion. The tags beside a name say where an agent comes from: **Defined by the host** (the default orchestrator the host registers) (a **Customized** tag appears once a tenant changed it). The list is an adaptive `LariDataTable`: it never scrolls sideways and lays itself out by the width of its container ([Adaptive lists](adaptive-lists.md)). The delegation tree is on the **Hierarchy** tab; the open tab is kept in the address as `?view=agents|hierarchy`.

#### 16. Agent hierarchy

![Agent catalog, Delegation hierarchy tab: the delegation hierarchy tree with the default orchestrator, its first-level agents and, under Support Triage, two delegation-only agents](../screenshots/ui/16-agents-hierarchy.png)

**What you can do here:** see who delegates to whom: the root orchestrator first, its first-level agents and the agents they delegate to, each agent once with its role tag, a second line with its delegation mode and target count, and a Disabled mark or CLI tag where they apply; search and Expand all / Collapse all sit above the tree. Choosing an agent switches to the Agents tab and opens it in the editor. With no delegation at all the tab explains how to create one instead of showing an empty tree.

#### 17. Agent editor: identity and model

![Edit agent dialog with the name, provider, model, description, tags, system prompt and model parameters of the documentation assistant](../screenshots/ui/17-agents-editor-identity.png)

**What you can do here:** set the name, provider and model (a combo of the provider's models with a custom entry), the prompt, the sampling parameters and the reasoning effort and output, then the risk level, manual approval and the roles or profiles allowed to run the agent.

#### 18. Agent editor: capabilities

![Agent editor on the Identity and model section, with the section list on the left (Identity and model, Instructions, Model settings, Tools and skills, Knowledge and memory, Delegation, Governance and security), the First-level agent banner with the delegation targets, the name, execution type, provider, model, description, tags and the Agent active switch](../screenshots/ui/18-agents-editor-capabilities.png)

**What you can do here:** edit an agent in one dialog with a list of sections on the left: Identity and model, Instructions, Model settings, Tools and skills, Knowledge and memory, Delegation, and Governance and security. The banner on top says whether the agent is a first-level agent and how many agents it can delegate to, and `Show delegation targets` lists them. The image shows the first section (name, execution type, provider, model, description, tags and the active switch); tools, skills, knowledge collections and the delegation mode are in the sections further down (see also [image 92](#92-agent-editor-governance-and-capabilities)).

#### 19. Agent editor: response schema

![Agent editor response schema section with the structured-answer switch, schema name, strict flag and the JSON Schema of a person object](../screenshots/ui/19-agents-editor-response-schema.png)

**What you can do here:** make the agent answer with JSON that follows a JSON Schema, validated by the runtime. See [Structured output](../runtime/execution-loop.md#structured-output).

#### 20. Agent editor: hooks

![Agent editor hooks section with the explanation and one new, empty hook: name, event, action, tool and condition](../screenshots/ui/20-agents-editor-hooks.png)

**What you can do here:** attach hooks that run a tool (or a host-registered command) on a run event, with an optional condition. The form shows the hook as it starts: a name, the event, the action, the tool and a condition written with the fields and operators listed under it. The agents of the live stack have no hook at the moment, so the form was opened empty and not saved. See [Hooks and placeholders](../runtime/hooks-and-placeholders.md) and [the hook events of a run trace](#89-run-trace-hook-events).

#### 21. Agent editor: provider settings

![Edit agent dialog scrolled to the Provider settings for this agent section of an Anthropic agent: prompt caching, cache TTL, cache mode, cache tools, legacy thinking budget, max retries, forced tool choice policy and default effort, each with its Reset to default link](../screenshots/ui/21-agents-editor-provider-settings.png)

**What you can do here:** below the reasoning controls, the "Provider settings for this agent" section lists the settings the chosen provider lets one agent override. Each shows the provider's own value as "Default: ..." and a `Reset to default` link that is active only for a value you changed; a setting you leave alone follows the provider configuration. Nothing is overridden for this agent.

#### 22. Host agent, customized

![Edit dialog of the default agent: the notice that the host defines it and this tenant customized it, the host default under the description with a Use host default link and a locked name](../screenshots/ui/22-agents-host-agent-editor.png)

**What you can do here:** change the agent the host defines for this tenant. What you save is a customization of this tenant only; fields you do not change keep following the host. The notice says so, each changed field shows the host default, and **Reset to default** erases the customization. The name cannot be changed and the agent cannot be deleted (disable it instead). See [Agents](../core/agents-and-runs.md).

#### 23. Reset to default (confirmation)

![Reset to default confirmation: it lists the customized fields that will be erased and says that runs in progress are not affected](../screenshots/ui/23-agents-host-agent-reset-confirm.png)

**What you can do here:** confirm or cancel the return to the host definition. The dialog names every field that will be erased (here Description, System prompt, Knowledge collections); runs already in progress keep the version they started with.

### Agent Runs

#### 24. Agent Runs

![Agent Runs page with the search text How, the agent support-assistant and the state Completed chosen, the Clear filters link, the count line, the sort menu and a list of runs with agent, message, state, time, duration, cost, a View trace button and a row menu](../screenshots/ui/24-runs-history.png)

**What you can do here:** find a run: search the first words of the message, filter by agent, state (several allowed), period and provider and model (under `More filters`), hide delegated runs, sort (newest, oldest, longest first) and page with `Load more`. The active filters stay in the address, so a filtered list can be bookmarked; the image shows the search text `How` with the agent support-assistant and the state Completed chosen, and `Clear filters` removes them. Each row shows the duration and the cost, a button to its trace (`View trace`) and a row menu whose entries include `Open chat`. The entry is "Agent Runs" in the Knowledge & AI group. On a phone the rows are cards and the filters open in a drawer ([image 100](#100-agent-runs-on-a-phone-the-filters-drawer)); [image 99](#99-agent-runs-search-and-delegated-runs) shows a search for delegated runs.

#### 25. Run trace

![Run trace page listing the ordered events of one run: started, usage, the memory save and knowledge search tool calls, model request, output and completed](../screenshots/ui/25-runs-trace.png)

**What you can do here:** inspect every event of one run in order, expand tool parameters and results, copy the trace as JSON, and follow delegated child runs. Reachable at `/runs/:runId`. See [Chat, run events and trace](index.md#chat-run-events-and-trace). Consecutive output events are folded into one row. The **Run completed** row opens on a **Final response** block (the answer assembled from the output events, with a Copy button).

### Approvals

#### 26. Approvals: pending

![Approvals page on the Pending tab with the filters (risk, dates, kind, background status, agent, tool name) above a list of pending tool calls, each with its tool, risk, arguments, agent, requester, request date, Approve and Deny buttons and a row menu](../screenshots/ui/26-approvals-pending.png)

**What you can do here:** see the tool calls that wait for your decision (an administrator sees those of the whole tenant), filter them by risk, date, kind, background status, agent and tool name, approve, deny with a reason, open the run (`View run`) or its trace. A background action carries a **Background** badge and its action id (two of the requests in the image are background actions): approving it does not resume the run, the agent reads the result later. See [Background tools](../runtime/background-tools.md).

#### 27. Approvals: history

![Approvals page on the History tab with approved, denied and succeeded decisions of inline tools and background actions, each with the decision, who decided and the agent](../screenshots/ui/27-approvals-history.png)

**What you can do here:** review the decisions already taken, with the decision (approved, denied, cancelled, succeeded, failed, expired), who took it, the agent and the reason. A background action shows its outcome once the executor ran it. A long reason is shortened in the row; the details drawer of a background action shows it in full.

#### 28. Approvals: deny dialog

![Deny dialog with the required reason typed in a text area and the Deny tool call button](../screenshots/ui/28-approvals-deny-dialog.png)

**What you can do here:** deny a call with a reason (3 to 500 characters); the agent receives the reason as the result of the tool call and can adapt. The reason is also recorded in the audit trail.

#### 29. Approvals: background action details

![Details drawer of a succeeded background action with its status, tool, risk, arguments, agent, requester, request time, decision, attempts and the timeline](../screenshots/ui/29-approvals-background-details.png)

**What you can do here:** open the record of a background action: its status, the arguments summary (never the raw arguments), who requested it, when it was decided and, once it ran, its result or its error; approve, deny, cancel it or open its trace from the drawer.

### RAG

#### 30. RAG collections and documents

![RAG page with the Help center collection selected, its test search box, its document list (three indexed sources, Ready, with their chunk counts) and the add-knowledge panel](../screenshots/ui/30-rag-collections.png)

**What you can do here:** create collections, add or import documents (with a chunking preview), test a search against the collection, open a document to edit its metadata and retry failed documents. The documents are `Ready` because an embedding provider indexed them (the image comes from the offline demo host, whose client is `local-echo`); without one they stay `Failed`. See [RAG](../rag/index.md).

#### 31. RAG: duplicate upload

![Confirmation dialog saying that the collection already holds a document with the same content and offering to replace it instead of indexing it twice](../screenshots/ui/31-rag-duplicate-notice.png)

**What you can do here:** learn that the content is already in the collection and choose to replace the existing document or cancel, so the same text is never indexed twice.

#### 32. RAG policies

![RAG policy templates with a hybrid search policy](../screenshots/ui/32-rag-policies.png)

**What you can do here:** define reusable search and chunking policies (vector, keyword or graph sources, fusion, result count) and bind them to agents.

### Memory

#### 33. Memory governance

![Memory policies with the tenant policy: active tiers, durable memory switch, retention and ranking strategy, above the Governance, Templates, User memories and Graph tabs and the Audit trail count](../screenshots/ui/33-memory-governance.png)

**What you can do here:** enable durable memory, set retention in days, choose the ranking strategy, override per agent and read the memory audit trail. Memory is a screen with four tabs (Governance, Templates, User memories and Graph).

#### 34. Memory templates

![Templates tab with one memory policy template, with its active tiers, ranking and auto-inject setting](../screenshots/ui/34-memory-templates.png)

**What you can do here:** keep reusable memory policy templates (tiers, ranking, auto-inject) and bind one to an agent.

#### 35. Memory: user memories

![User memories tab with an explanation, filters and six fictional memories of four customers: excerpt, date, user, agent, category, tier and view and delete actions](../screenshots/ui/35-memory-user-memories.png)

**What you can do here:** browse what agents remember about users, filter by text, date, user and agent (more filters under `More filters`), view a memory and delete one or several after a confirmation. Only an excerpt is shown, cut to the width of its column; retention and tiers are set under Governance. Administrators only.

#### 36. Memory: memory drawer

![Drawer with the excerpt of one memory and its user, date, agent, session, run and memory id, and a Delete memory button](../screenshots/ui/36-memory-user-memory-drawer.png)

**What you can do here:** read the excerpt (at most 200 characters are kept in the list) and its metadata, and delete the memory.

### Skills and prompts

#### 37. Skills

![Skill catalog with the built-in skills and two tenant skills](../screenshots/ui/37-skills-catalog.png)

**What you can do here:** create, edit, enable and import `SKILL.md` skills that agents can search and activate. See [Skills](../skills/index.md).

#### 38. Prompt catalog

![Prompt catalog listing the two tenant prompts and the built-in prompts with their description, status and version](../screenshots/ui/38-prompts-catalog.png)

**What you can do here:** keep reusable prompt templates for the tenant (create, edit and delete your own; the built-in ones are read-only). Shown while the Prompt Catalog module is enabled. See [Prompts](../prompts/index.md).

#### 39. RAG: Graph tab, Entities mode

![RAG Graph tab in the Entities mode with counts of entities, relationships, documents and chunks, an entity list, and the selected entity Qdrant with a node-link picture of its neighbors, the neighbors table and its source chunks](../screenshots/ui/39-rag-graph-entities.png)

**What you can do here:** explore the RAG document graph of the tenant: counts and entity types, a search by name and type, and for one entity its neighbors (entities mentioned in the same chunks, with the shared-chunk count), the chunks that mention it (`Open in RAG` opens the chunk in the Documents mode) and a picture of the neighborhood. Read-only. The Documents and Entities switch at the top of the Graph tab chooses between this view and the per-collection one. The graph was filled by entity extraction (a model reads each chunk) into Neo4j; the same entity is listed once however many documents mention it.

#### 40. RAG: Graph tab, empty entity graph

![RAG Graph tab in the Entities mode with an empty graph: a message that the graph fills when documents are indexed with entity extraction, and a button to read how it works](../screenshots/ui/40-rag-graph-entities-empty.png)

**What you can do here:** read why the graph is empty (it fills when documents are indexed with entity extraction turned on into a graph storage module) and follow the link to the [RAG guide](../rag/index.md). This is what a host with a graph module and no extraction shows.

#### 85. RAG: Graph tab

![RAG Graph tab with the collection select, the counts of the collection, the document list and, for the selected document, the graph explorer (toolbar, type legend and a node-link picture of its entities) and the table of its chunks with their section](../screenshots/ui/85-rag-graph-tab.png)

**What you can do here:** inspect what was indexed, per collection and document: how many documents, chunks, entities and relationships the graph holds, and for one document its chunks (read from the vector store, so they show even without a graph) with the section each came from and the entities extracted from it. A document without graph entries says so and points to `Rebuild graph`. See [RAG](../rag/index.md).

#### 86. RAG: chunk drawer

![Drawer of one chunk over the RAG Graph tab: its section, character range and text, the embedding record (vector store, point id, dimensions, distance, embedding module) with the stored payload keys, a Show vector button, the entities of the chunk and the previous and next chunk](../screenshots/ui/86-rag-graph-chunk-drawer.png)

**What you can do here:** read one chunk as the agents see it, see how it is stored (the collection, the point id, the dimensions, the distance and the embedding module that produced it), reveal the vector itself with `Show vector`, see the entities mentioned in it and move to the neighbouring chunks.

#### 87. RAG: document editor

![RAG page with a document selected: the document list on the left and, on the right, the document metadata form with title, description, tags, importance and a Re-index button](../screenshots/ui/87-rag-document-editor.png)

**What you can do here:** change the title, description, tags and importance of an indexed document (they factor into relevance), `Re-index` it (saving metadata re-indexes all its chunks) or delete it.

#### 88. RAG: import dialog

![Import documents dialog of a collection: choose files (up to 10, 25 MB each, the accepted extensions) and the chunking strategy, maximum tokens per chunk and overlap](../screenshots/ui/88-rag-import-dialog.png)

**What you can do here:** import several files at once into the selected collection, choosing the chunking (strategy, tokens per chunk, overlap) before they are split and embedded.

#### 89. Run trace: hook events

![Run trace of a run of an agent with hooks: one-line rows for each hook that started, failed or completed on the run start (a tool error, a schema mismatch and two hooks that succeed), between the Run started event and the first usage event](../screenshots/ui/89-runs-trace-hooks.png)

**What you can see here:** hook events are shown as compact rows, not cards: which hook (its name), which event it hooked, the action and tool it ran, how long it took, and for a failed hook the error text. The hooks of this run failed on purpose to prove that a failing hook is reported and does not stop the run, which completed. See [Hooks and placeholders](../runtime/hooks-and-placeholders.md).

#### 90. Run trace: a tool call opened

![Run trace with the knowledge-base search step opened: its parameters (the query and the collection) and its result](../screenshots/ui/90-runs-trace-expanded.png)

**What you can do here:** open a step to read the parameters the model sent and the result the tool returned, exactly as written (line breaks are real line breaks, not escaped), with a copy button on each block.

#### 92. Agent editor: governance and capabilities

![Agent editor scrolled to the Delegation and Governance and security sections: the RAG and memory policy template selects, the delegation mode and targets, the risk level, the manual approval switch and the access profiles select](../screenshots/ui/92-agents-editor-governance.png)

**What you can do here:** below the RAG and memory policy templates, choose how the agent finds delegation targets (the delegation mode and the targets), set the risk level of the agent, require a manual approval before it runs and restrict it to users who hold certain access profiles (administrators can always run it).

#### 93. Host agent as the host defines it

![Edit dialog of the default agent: the root orchestrator banner with the agents it can delegate to, the notice that the host defines it, the locked name, the automatic provider and the system prompt](../screenshots/ui/93-agents-host-agent-editor-default.png)

**What you can do here:** read the agent the host defines (the root orchestrator and the agents it may delegate to) and, if needed, customize it for this tenant; until you save a change the notice says the tenant follows the host. The customized state with its **Reset to default** is [the customized agent](#22-host-agent-customized).

#### 99. Agent Runs: search and delegated runs

![Agent Runs with the text How in the search box and the agent support-assistant chosen, with any state: the matching runs, each with its message, state, time, duration and cost](../screenshots/ui/99-runs-history-search.png)

**What you can do here:** search the first words of the message (two characters at least; a hint appears while one is typed) and filter by agent. A run that an agent delegated to another is marked **Delegated** and links to its parent with `Open parent run`; the image shows the runs of the support assistant found by the search; none is marked Delegated, because the offline model of the demo host never delegates to another agent. `Hide delegated runs` (under `More filters`) shows only the top-level runs.

#### 100. Agent Runs on a phone: the filters drawer

![Filters drawer of Agent Runs on a phone: search, Agent, State with Completed chosen, Period, Provider and model, Hide delegated runs, Clear filters and Show runs](../screenshots/ui/100-runs-history-phone.png)

**What you can do here:** below 576 px the rows are cards and the same filters open in a full-width drawer; `Show runs` closes it and `Clear filters` resets them.

#### 101. RAG: new collection dialog

![New collection dialog with the name, description, the Embedding module select open (Host default, Anthropic, Google Gemini API, OpenRouter), the Embedding model note, the dimensions and the retrieval options](../screenshots/ui/101-rag-new-collection.png)

**What you can do here:** create a collection and choose which enabled model module embeds it (empty means the host default) with an optional model note; the dimensions must equal the size the module returns. After creation the embedding is shown read-only.

#### 102. Memory: audit trail

![Audit trail of the memory governance: a filter by user, the number of events shown and a table of when, user, action (here Write) and detail, with user names instead of ids](../screenshots/ui/102-memory-audit.png)

**What you can do here:** read the memory searches, writes and deletions of the tenant (filter by user, choose how many events to show). Users appear by name.

#### 121. Memory: nested tab bar

![Memory policies header with the main tabs Governance, Templates, User memories and Graph and, under Governance, the sub-tabs Tenant policy, Agent override and Audit trail](../screenshots/ui/121-memory-nested-tabs.png)

The Memory screen has a **nested tab bar**: the main tabs Governance, Templates, User memories and Graph, and under Governance the sub-tabs Tenant policy, Agent override and Audit trail (with its count).

#### 139. Memory: Graph tab, memory map

![Memory screen on the Graph tab in the Memory map mode: the mode switch, the user picker, the category, tags and search filters, the line with the effective extraction provider and model, the count of memories and a node-link picture of the user, the agent that saved the memories, the memory categories and the memories](../screenshots/ui/139-memory-graph.png)

**What you can do here:** see what the memory store holds for one user as a picture: the user in the middle, the agent that wrote each memory, the categories and one node per memory (the text is clipped; hover shows it all). Filter by category, tags and text; **Graph** and **List** switch between the picture and a table; **Reload** reads it again. An administrator who holds `lari.memories.read_all` can pick another user (each view is then recorded in the audit trail). The map comes from the memory store, so it works without extraction. The line under the filters states which provider and model extract entities and relations and which verification applies; they are set in the [memory policy](#148-memory-policy-graph-extraction). See [Memory graph](../administration/index.md#memory-graph).

#### 140. Memory: Graph tab, entities and relations

![Memory Graph tab in the Entities and relations mode: counts of memories, entities and relations, the extra filters (entity type, minimum confidence, checked relations only) and a picture of the user connected to the extracted entities, one relation drawn as a red dashed line](../screenshots/ui/140-memory-graph-entities.png)

**What you can do here:** read what the extraction found in the memories: people, organizations, places, technologies, projects and events as nodes, and the relations between them and the user as lines. A **denied** relation (the memory says the user no longer uses MongoDB) is a red dashed line. Extra filters: entity type, minimum confidence and **Checked relations only** (relations that the second model call confirmed against the memory text). Choose a node to open its drawer.

#### 141. Memory: Graph tab, list view

![Memory Graph tab in the Entities and relations mode as a list: a table of nodes with kind, type and mentions, and a table of relations with from, relation, to and evidence, where each relation carries a green checked tag and one also a red denied tag](../screenshots/ui/141-memory-graph-relations-list.png)

**What you can do here:** read the same graph as two sortable tables, which is the accessible alternative to the picture and the easier way to scan many entities. The state tags are told by words as well as colour: **checked** (the verification confirmed the relation) and **denied** (the memory negates it); **waiting** and **failed** appear beside the counts while memories are still queued or their extraction failed.

#### 142. Memory: entity drawer

![Drawer of the entity MongoDB over the Graph tab: kind, type and mentions, Linked to with a denied relation to the user, and the evidence quotes from the memories with the supporting text highlighted and the denied and checked tags](../screenshots/ui/142-memory-graph-entity-drawer.png)

**What you can do here:** see why the graph holds an entity: its neighbours (the direction and the relation, with a **denied** tag when the memory negates it and the number of memories behind it) and the **evidence**, the quote of each memory with the exact words highlighted, the category, the confidence and whether the relation was checked. Opening an entity of another user is audited.

#### 143. Memory: memory drawer in the graph

![Drawer of one memory opened from the memory map list: the memory text, its tags and the Extracted section with the extraction state, the entities found with their quotes and the relations](../screenshots/ui/143-memory-graph-memory-drawer.png)

**What you can do here:** read one memory and what the extraction made of it: its state, each entity with the words it came from and each relation with its quote. The memory text is fetched only when the drawer opens.

#### 144. Memory: test extraction

![Test extraction section of the Graph tab below the graph: a pasted Portuguese text, the Test extraction button and the result line with the entity and relation counts, the provider and model, and the entity tags and relation tags](../screenshots/ui/144-memory-graph-test-extraction.png)

**What you can do here:** paste up to 4000 characters and see what the extraction would keep (the entities with their type and the relations), with the provider and model that ran it. Nothing is written and no job is queued; the call is billed like an extraction. It is the way to try a provider, a model or a verification mode before saving it in the memory policy.

#### 145. Memory policy: ranking strategies

![Governance tab, Tenant policy: Ranking strategy with the strategy select showing Reciprocal rank fusion and its description, the tier weights, RRF k and the Results and relevance fields](../screenshots/ui/145-memory-policy-ranking.png)

**What you can do here:** choose how the results of the tiers are combined: **Score merge** (the best raw score), **Recency + importance**, **Weighted fusion** and **Reciprocal rank fusion** (by rank, with the tier weights and **RRF k**) and **Graph-boosted** (score merge plus a boost for the memories linked to the entities of the query, which needs the graph recall of the host). Each strategy shows its description and enables only the fields it uses (the others stay readable and keep their values). The values are checked with the same rules as the server.

#### 146. Memory policy: results, rerank and auto-injection

![Governance tab, Tenant policy: Results and relevance, Rerank with a model switched on with the rerank model and the number of candidates, and Context auto-injection switched on with the token budget and the previous-message switch](../screenshots/ui/146-memory-policy-retrieval.png)

**What you can do here:** set how many candidates each tier returns and how many memories a search keeps, the relevance floor, an optional **rerank** by a chat model (one model call per search; the model changes the order only) and **auto-injection**: the best memories are added to the conversation at the start of a run within a token budget, optionally using the previous message for short follow-ups. Rerank and auto-injection are off by default.

#### 147. Memory policy: embedding change needs a re-embedding

![Tenant memory policy with the Memory embedding section: a typed embedding model, the effective embedding in force, and a red notice that saving was refused because the vectors of the memories were made with another embedding, with a Start the re-embedding button](../screenshots/ui/147-memory-policy-embedding.png)

**What you can do here:** choose the embedding module, model and dimensions of the memories (empty follows the host default). A different embedding cannot be mixed with the stored vectors, so saving it is refused (`409`) while memories exist; **Start the re-embedding** embeds every memory again in the background and records the new embedding when the run starts. Until it completes the tenant keeps searching with the current vectors.

#### 148. Memory policy: graph extraction

![Tenant memory policy, Memory graph extraction section: the tenant switch, the extraction provider set to Anthropic with the model select, the verification provider and model, the verification mode, the minimum confidence and the line with the extraction in effect](../screenshots/ui/148-memory-policy-graph-extraction.png)

**What you can do here:** choose which provider and model extract entities and relations from the memories of the tenant, which one checks the relations (by default the same), how much the second call checks (**Off**, **Relations** or **All**) and the minimum confidence. An empty field follows the host default, then the default chat provider of the tenant; the tenant can switch the extraction off but cannot turn it on when the host has it off. The last line says what is in effect now.

#### 149. Memory policy: re-embedding and backfill

![Re-embedding and backfill card with a completed re-embedding run, its progress bar and counters, the Start backfill button, and the Vector queue counters with the note about dead jobs](../screenshots/ui/149-memory-policy-reindex.png)

**What you can do here:** follow the background run that embeds the memories again (re-embedding) or embeds the ones that never reached the vector tier (backfill): state, progress, counters and times; cancel it, or start a backfill. One run at a time. Under it the vector queue shows waiting, running, failed and dead jobs; dead jobs are kept for seven days and can be requeued.

#### 150. Memory policy: agent override

![Governance, Agent override: the agent select with Docs Assistant, then the per-agent form with retention left to inherit, the ranking strategy override, the tier weights, the result limits, rerank and auto-injection and the Save agent override button](../screenshots/ui/150-memory-agent-override.png)

**What you can do here:** give one agent its own memory policy: switch durable memory off for it, set its own retention, ranking strategy, limits, rerank and auto-injection. An agent without an override follows the tenant policy; a field left empty inherits.

#### 151. Memory policy template editor

![New memory policy dialog: name, description, Customize memory configuration switched on, the tiers (FullText, Vector and Graph), the strategy Graph-boosted with its description and the weight, results and rerank fields](../screenshots/ui/151-memory-template-editor.png)

**What you can do here:** write a reusable memory policy template: a name and, when customized, the active tiers, the ranking strategy with its weights, the limits, rerank and auto-injection. The template is checked like the ranking policy of a tenant (a strategy that needs a tier the template does not activate is refused) and is bound to an agent.

#### 153. Memory: extraction jobs that need attention

![Graph tab of Memory in the Entities mode with the list Extraction jobs that need attention: one memory whose entity extraction failed, its state, the number of attempts and the error, and the Retry these jobs button](../screenshots/ui/153-memory-graph-failed-jobs.png)

**What you can do here:** see which memories the graph extraction could not process (failed, dead after its attempts, or skipped for a budget) and queue them again with **Retry these jobs** once the cause is fixed. The memory itself is saved and searchable either way; only its entities and relations are missing until the job succeeds.

## Administration

Users, Integrations, Storage and Analytics.

### Users

#### 41. Users

![Users list with the five demo users, their access profiles (one chip per profile) and an active status, a search box, a sort select and the count of active users](../screenshots/ui/41-users-list.png)

**What you can do here:** review users with their access profiles and status, search them, change the access profiles and activate or deactivate accounts (the pencil opens the edit dialog, [image 96](#96-users-edit-dialog)). On a narrow screen each user becomes a stacked record (see [Phone: a table as cards](#77-phone-a-table-as-cards)).

### Integrations

#### 42. Integrations: API tools

![Integrations page, API Tools tab, listing the three managed API tools of the shop (a refund, an order lookup and a shipping notice) with method, address and status](../screenshots/ui/42-integrations-api-tools.png)

**What you can do here:** register HTTP API tools with parameters, risk level and approval rules, test them, and enable or disable them per tenant.

#### 43. API tool: activity label and execution mode

![Edit API tool dialog with the friendly name, method, description, the Activity label and the Execution select set to run in the background after approval](../screenshots/ui/43-integrations-api-tool-activity-execution.png)

**What you can do here:** give a tool an **Activity label** (shown in the chat while the tool runs, with `${parameter}` placeholders) and choose its **Execution**: run inline, or return immediately and run in the background after an approval.

#### 44. API tool: authentication with a secret

![New API tool dialog with the Bearer token authentication type and a select that lists the tenant's secret keys](../screenshots/ui/44-integrations-api-tool-authentication.png)

**What you can do here:** give an API tool a bearer token, an API key header or basic credentials by choosing the key of a tenant secret. The dialog stores only the key; the value is read when the tool is called and is never returned. Secrets are created on the [Secrets](#64-secrets) page.

#### 45. Integrations: MCP servers

![Tools and MCPs page, MCP servers tab, with the registered server northwind-inventory, whose tools have not been discovered yet](../screenshots/ui/45-integrations-mcp-servers.png)

**What you can do here:** register MCP servers (a local stdio process, or a remote server over HTTP or SSE), discover their tools and set a policy per tool. A remote server needs an entry on the host's allow-list; the server shown is registered but its tools have not been discovered yet.

#### 46. MCP server transports

![New MCP server dialog with the transport select open, listing stdio, HTTP and SSE](../screenshots/ui/46-integrations-mcp-transports.png)

**What you can do here:** choose how the server is reached: a local stdio process (command, arguments, working directory and environment variables), a remote Streamable HTTP server or a remote SSE server.

#### 47. MCP server HTTP form

![New MCP server dialog for an HTTP server with a name, an https URL and the authentication select](../screenshots/ui/47-integrations-mcp-http-form.png)

**What you can do here:** register a remote server by URL and authenticate to it with a header taken from a secret. The host operator decides which hosts may be reached (the allow-list named in the dialog), and the tools of a new server stay disabled until reviewed.

### Storage

#### 48. Storage preferences

![Storage preferences listing the storage usages with their description and writer, a provider select for the configurable ones and the reason for the local-only ones, then the Provider layout table, the empty stored preferences and the Set a preference form](../screenshots/ui/48-storage-preferences.png)

**What you can do here:** see every storage usage with what it stores and who writes it, and choose which enabled storage provider serves each configurable usage for the tenant; the usages that stay on the host disk say why. The read-only **Provider layout** table shows the base path, tenant folder and store check of the provider, and **Stored preferences** with the **Set a preference** form change the choice. See [Admin and tenant preferences](../storage/admin-and-preferences.md).

### Analytics

#### 49. Usage analytics

![Usage analytics with session, token and cost totals, the line with the days read from daily roll-ups and from raw rows, the tables by agent and by user and the Executions table by executor, provider, model and agent](../screenshots/ui/49-analytics-usage.png)

**What you can do here:** pick a date range and see sessions, tokens and estimated cost by agent and by user, how many days of the range came from daily roll-ups and how many from raw ledger rows, and the **Executions** table (calls by executor, provider, model and agent, including failed attempts and calls that reported no usage). The `Costs` tab holds the cost breakdown. An agent that was deleted shows its stored name muted with "(deleted)", or "unknown agent" with a short id when no name was stored. By agent and By user are full-width tables (sortable by any column, a share-of-cost bar per row, cost per session, 15 rows per page); the tables never scroll sideways: when their container narrows, the columns of lower priority move into a row detail ([Adaptive lists](adaptive-lists.md)). Under the totals a line says how many days of the range came from daily roll-ups, **Reprice interval** and **Recompute rollups** open the maintenance dialogs (images 104 and 105), and the **Parquet export** card at the bottom (image 106) shows the export state.

#### 50. Usage analytics: costs and generation

![Costs tab of the analytics with the cost over time (per day, per week beyond 45 days), the top agents and models by cost, the by model table and the embeddings by purpose](../screenshots/ui/50-analytics-costs.png)

**What you can do here:** follow the estimated cost over time in a fixed-height chart (hover it, or focus it and use the arrow keys, for the exact cost, tokens and sessions of a day or week), see which agents and models cost the most (up to six, the rest is one Other bar), and read the by model table and the embeddings and supporting calls by purpose (entity extraction, ingest, search, memory). Amounts show as many decimals as the price needs, because a short run costs a fraction of a cent. The Generation by model table (images, speech and video, billed by their own units) appears once a media provider was used; the demo host has a few such rows.

#### 94. API tool: authentication, headers and policy

![Edit API tool dialog scrolled to the Parameters, Authentication, Headers and Policy blocks (active, require approval, risk, timeout, roles, permissions) and the Controlled test](../screenshots/ui/94-integrations-api-tool-options.png)

**What you can do here:** declare the parameters the model sees, how the tool authenticates (a secret reference), fixed headers, who may call it (status, approval, risk, timeout, roles, permissions) and run a controlled test with a JSON body.

#### 95. MCP server: configure and discovered tools

![Configure server dialog for the HTTP MCP server: transport, name, URL with the allow-list note, authentication and the discovered tool with its enabled switch, risk, approval and execution](../screenshots/ui/95-integrations-mcp-edit.png)

**What you can do here:** review each tool the server exposes before enabling it: its description, risk level, whether it needs an approval and whether it runs inline or in the background.

#### 96. Users: edit dialog

![Edit dialog of one user with the Active switch, the Access profiles select with one profile chosen, the effective permissions count with a Show list link and the Cancel and Save user buttons](../screenshots/ui/96-users-edit-dialog.png)

**What you can do here:** activate or deactivate the account, change the access profiles of the user (a person can do everything their profiles allow together) and open the list of effective permissions that follow from them.

#### 104. Usage analytics: reprice interval

![Reprice interval dialog over the usage analytics: an explanation that token rows are priced again with the prices in force today, a date range and the Cancel, Preview (dry run) and Reprice rows buttons](../screenshots/ui/104-analytics-reprice-dialog.png)

**What you can do here:** pick an interval and recompute the cost of its token rows with the prices in force today (for example after a price catalog update). **Preview (dry run)** shows what would change without writing; **Reprice rows** is enabled once the interval is valid. Generation rows keep their charge and a row with no price now keeps its recorded cost. The action is audited.

#### 105. Usage analytics: recompute rollups

![Recompute rollups dialog over the usage analytics with a date range and its buttons](../screenshots/ui/105-analytics-recompute-dialog.png)

**What you can do here:** mark the rolled days of an interval to be rebuilt from the raw ledger rows at the next pass (the button names the number of days of the interval); the figures do not change meanwhile. The line under the date range of the page says up to which day the roll-ups go and how many days of the range came from roll-ups and from raw rows.

#### 106. Usage analytics: Parquet export

![Parquet export card of the usage analytics: the Module not enabled notice (the host export is on, the tenant module is not), last run never, datasets, files written, the interval picker, the Force box and the disabled Run now button](../screenshots/ui/106-analytics-export-card.png)

**What you can do here:** see the state of the optional Parquet export of the ledger, generation rows and daily roll-ups: when it last ran, which datasets it writes and how much it has written. In the image the host export is on but this tenant has not enabled the Usage export (Parquet) module, so the notice says nothing is exported and **Run now** is disabled. With the module enabled the button runs the export for an interval (**Force** writes days again even when nothing changed). User ids are written as keyed hashes.

## Platform setup

System, Tenants, Secrets, Pricing and Placeholders.

### System

#### 51. System settings

![System settings tab with registration toggles and default roles for new users](../screenshots/ui/51-system-settings.png)

**What you can do here:** allow or block self-registration and local or external sign-in, set the default roles, permissions and default agent for new users.

#### 52. Regional settings

![Regional tab of System with the locale, the default currency and the time zone and a preview of how a date and an amount are shown](../screenshots/ui/52-system-regional.png)

**What you can do here:** set the locale, the default currency and the time zone of the tenant; a preview shows how dates and amounts will look. They are saved on their own, apart from the registration settings.

#### 53. Context settings

![Context settings with toggles for the intelligent context of the default orchestrator](../screenshots/ui/53-system-context.png)

**What you can do here:** choose which permission-filtered metadata (agent catalog, RAG collections, workspace inventory, retrieval guidance) the default orchestrator receives.

#### 54. System status

![System status: a Copy support report button, the all-clear attention banner, the Dependencies health table (Redis, Qdrant, Neo4j, object storage, Loki, Prometheus, MongoDB with state, latency and last healthy time), and the cards for persistence, vector and graph store, providers, observability, storage, remote MCP, budgets, approvals waiting, backup, retention, limits and build](../screenshots/ui/54-system-status.png)

**What you can do here:** read the install at a glance. The banner says whether something needs attention (here "Nothing needs attention"); the tiles count the enabled agents, the connected integrations, the active users, the active budgets, the enabled RAG collections and the registered placeholders; the **Dependencies** table is the result of the health probes of this API process (state, latency, last healthy time). **Copy support report** puts a redacted summary of this page on the clipboard to attach to a support request. The other sub-tabs are Services (the cards of [image 118](#118-system-status-services)), Operations, [Storage and health](#83-storage-and-health) and Modules. See [Administration screens](administration.md).

#### 55. Modules that need configuration

![Modules table with Anthropic, Google Gemini and OpenRouter enabled and marked API key missing](../screenshots/ui/55-system-module-needs-configuration.png)

**What you can see here:** a provider module that is enabled but lacks a required parameter says "API key missing" under its switch, so it is clear why a chat with it would fail. The three modules were enabled without a key only to show the state.

#### 56. Module settings: model and API version

![Configure dialog of the Anthropic module with the default model combo open, listing the provider's models and the pre-filled claude-haiku-5-5](../screenshots/ui/56-system-module-configure-model.png)

**What you can do here:** pick the default model from the provider's models (or its known models while the provider cannot be reached) or enter a custom id; a new module starts with a cheap default (for example `claude-haiku-5-5` for Anthropic, `google/gemini-3.5-flash-lite` for OpenRouter and `gemini-3.5-flash-lite` for Gemini). Without provider credentials the list comes from the provider's price list.

#### 57. Module settings: API version (dark)

![Configure dialog in the dark theme with the API version combo open: the supported versions and a custom value entry](../screenshots/ui/57-system-module-configure-api-version-dark.png)

**What you can do here:** pick an API version from the supported ones or enter a newer one in the documented format.

#### 58. Module settings: version format

![Configure dialog with a custom API version that does not match the format, and the message under the field](../screenshots/ui/58-system-module-configure-version-format.png)

**What you can see here:** a value that does not match the documented format is refused with a message under the field before it can be saved.

#### 59. Module settings: typed fields

![Configure dialog of the Anthropic module with Advanced settings open, showing a write-only secret field, the default model combo with the pre-filled model, on/off switches, a select and number fields with their unit](../screenshots/ui/59-system-module-configure-typed-fields.png)

**What you can do here:** every module parameter is rendered by its type: a secret field that is stored encrypted and never shown again, a model combo, an on/off switch, a select with fixed choices, and numbers with their unit (tokens, seconds, minutes). Parameters start with their defaults pre-filled. Required parameters carry a badge, and a parameter the host manages is shown read-only.

#### 60. Module configured: key saved

![Modules table after a key was saved for Anthropic: the API key missing line is gone while the other two providers still show it](../screenshots/ui/60-system-module-key-saved.png)

**What you can see here:** saving the missing parameter clears "API key missing" on that row at once. The key is a placeholder with no value at any provider, stored encrypted by the throwaway host.

### Tenants

#### 61. Tenants

![Tenant management on a host with several tenants: the Tenants and Access tabs, the Add tenant button and the tenant list with the default tenant, two more and a suspended one, their status, log hash, number of users and the Switch to this tenant link](../screenshots/ui/61-tenants-list.png)

**What you can do here:** see every tenant with its status and the number of users (the **Users** column counts the active members, sorts, and its number opens the Access tab on that tenant), suspend or delete tenants, switch to another tenant (`Switch to this tenant`, the current one is marked), and **Add tenant**. The screen has two tabs, **Tenants** and **Access**, kept in the address as `?view=tenants|access`. The first tenant is protected from deletion. The single-tenant or multi-tenant mode is chosen in the tenant settings of System, and the screen requires `lari.tenants.manage`. Tenants is its own screen (`/admin/tenants`), not a tab of System. The **Log hash** column shows the short keyed hash that run log lines carry instead of the tenant id (copy it to find a tenant's lines in Loki).

#### 62. Add tenant dialog

![The Add tenant dialog over the tenant list: the single-tenant notice, required Tenant ID and Display name, the inline message "Enter a tenant ID." under the empty id, the hint, and the disabled Add tenant button](../screenshots/ui/62-tenants-add-modal.png)

**What you can do here:** create a tenant without leaving the list. Both fields are required, the messages appear under a field once it was touched, the submit button stays disabled until the form is valid and says what is missing, a refusal by the server appears inside the dialog, and Escape or the close icon ask before discarding typed text. On success the dialog closes, the list reloads and the focus returns to the button.

#### 63. Tenants: access tab

![The Access tab of the Tenants screen: the tenant resolution mode, the selected tenant "Northwind Outfitters · 5 users", the tenant and user selects, the active switch, the access profiles and the host-level permissions of the selected user](../screenshots/ui/63-tenants-access.png)

**What you can do here:** grant a user of the current tenant access to another tenant and choose their access profiles there. The tenant select shows each tenant with its user count and a heading repeats it for the selected tenant. The tab is reached from the Users column of the list or from the tab strip; saving access updates the counts.

### Secrets

#### 64. Secrets

![Secrets screen listing two secret names with an edit action and a row menu; no value is shown](../screenshots/ui/64-secrets-list.png)

**What you can do here:** create or replace encrypted secrets and delete them. Values are never returned after saving; reference a secret from admin-authored templates.

### Pricing

#### 65. Pricing: model prices

![Pricing screen on the Model prices tab filtered to the models used by agents: two models with provider and kind, a Source badge (Provider or Override), input, output and cached prices per 1M tokens and a status](../screenshots/ui/65-pricing-model-prices.png)

**What you can do here:** see the price in force for every model and where it comes from (override, host configuration, provider table or catalog), filter by provider, kind, source, verification and freshness, search, and open the override dialog of any row. See [Billing and pricing](../core/billing-and-pricing.md#pricing-screen). Pricing is one screen with three tabs in Platform setup, after Secrets.

#### 66. Pricing: overrides

![Overrides tab of the Pricing screen listing three overrides: a speech model, the chat model and an image model, each with its prices, who set it and a revert action](../screenshots/ui/66-pricing-overrides.png)

**What you can do here:** list only the prices that were set on purpose (yours, with who set them, when and why, and the read-only ones from host configuration), edit or revert one, or add another with `Add override`. Overrides apply to the whole host, from the next call.

#### 67. Pricing: how prices are resolved

![How prices are resolved tab with the resolution order and the notes on unverified prices, media units and host-wide overrides](../screenshots/ui/67-pricing-how-resolved.png)

**What you can do here:** read the order in which a price is chosen (override, host configuration and provider table, catalog, unknown), what Unverified means, what happens with no price and which units image, speech, video and avatar calls are billed in.

#### 68. Pricing: override of a chat model

![Override dialog of a chat model with the currency, token prices, optional cache prices, long-context tiers and a required note](../screenshots/ui/68-pricing-override-dialog-chat.png)

**What you can do here:** override the price of a chat model per million input and output tokens (and the cached input and cache write prices), add long-context tiers, give the currency and the required "Why" note, and see a before-and-after cost preview before saving. The demo chat model is the offline `local-echo` model, which is unpriced by default.

#### 69. Pricing: override of a media model

![Add override dialog with the Image kind chosen: the token prices and the per-unit prices per image, per input image, per megapixel and per request, and the note field](../screenshots/ui/69-pricing-override-dialog-media.png)

**What you can do here:** override a media model with the unit its kind is billed in (per image, per input image, per megapixel, per 1,000 characters, per second of video, per request) next to the token prices that the table lists. A price left empty stays "Not priced"; the dialog shows the cost of a typical call as unknown until a price the kind is billed by is entered.

### Placeholders

#### 70. Placeholders

![Placeholders page with the read-only runtime catalog of 18 placeholders and the list of the tenant's three custom placeholders](../screenshots/ui/70-placeholders-catalog.png)

**What you can do here:** browse the system placeholders available to prompts and create tenant placeholders with a fixed value or a tool-resolved value. See [Placeholders](../placeholders/index.md). The tenant list in the image holds two placeholders with a fixed value and one that a tool resolves.

#### 83. Storage and health

![Storage and health tab: the figures of the tenant (usage ledger rows, runs and chat sessions with the rows per day for the last 14 days and the oldest row), the RAG collections with their chunks and vector points, the Neo4j entities and entity types, and the install-wide MongoDB and Qdrant figures](../screenshots/ui/83-system-storage-health.png)

**What you can do here:** see how much each store holds, for your tenant and for the whole install: rows per day, the oldest row of each dataset, per-collection documents, chunks and vector points (and whether chunks and points match), graph entities and types, and the size of the biggest MongoDB collections. The figures are read once and kept for ten minutes (the line above the cards says when); `Refresh` reads them again, at most once in a while. A source that cannot be read shows its state instead of numbers. See [Storage and health](../operations/index.md#storage-and-health).

#### 84. Modules

![Modules tab of System status listing the installed modules with their category, whether they are enabled for the tenant and their configuration status](../screenshots/ui/84-system-modules.png)

**What you can do here:** enable or disable each installed module for the tenant, open a module's parameters with `Configure` and choose the active vector store. Secret parameters (provider keys) are write-only: the screen never shows a stored key, and this image was taken without opening a dialog. Page 2 lists the Export category (Usage export, Parquet); the dialogs of two modules whose settings belong to the host are images 107 and 108.

#### 107. Module settings: host-managed (MongoDB)

![Configure MongoDB dialog: a note that the settings are managed by the host operator, the connection string as an empty read-only secret field and the database name read-only, each tagged Host managed, and a Close button](../screenshots/ui/107-system-module-configure-mongodb.png)

**What you can do here:** read which settings of a module the host operator owns. A host-managed key is shown read-only with the **Host managed** tag and the name of the configuration key it comes from; a secret one is never filled in. Only a **Close** button is offered, because nothing here can be saved.

#### 108. Module settings: usage export

![Configure Usage export (Parquet) dialog with the file prefix, the daily run time and the compression, each tagged Host managed and read-only](../screenshots/ui/108-system-module-configure-usage-export.png)

**What you can do here:** read the settings of the export module (`Billing:Export:Prefix`, `Schedule` and `Compression`); they are host-managed and cannot be edited here.

#### 118. System status: Services

![System status, Status tab, Services sub-tab: one card per service of the install](../screenshots/ui/118-system-services.png)

The System status screen has five sub-tabs: **Status** (image 54), **Services** (this image), **Operations** (image 119), **Storage and health** (image 83) and **Modules** (image 84). Services reports the connected services and what they are used for, one card each: persistence, vector and graph store, model providers, observability, storage provider, remote MCP and the access cache.

#### 119. System status: Operations

![System status, Operations sub-tab: budgets, approvals, backup, retention, limits and build](../screenshots/ui/119-system-operations.png)

Operations shows how the install is kept running: budgets, approvals, backup, retention, limits and the build.

#### 120. Storage and health: the Neo4j card

![Storage and health sub-tab with the Neo4j service picked: one card with the tenant figures on the left and the install-wide figures and health on the right](../screenshots/ui/120-system-storage-neo4j.png)

A service that both the tenant and the install report (Neo4j, MongoDB) is **one card**: your tenant's figures and the install-wide ones with the health row of the Status tab. One service is shown at a time; Refresh is accepted once a minute.

## Governance

Budgets and Audit.

#### 71. Budgets

![Budgets and limits with a list of four budgets (a currency budget for the tenant, a currency budget for an agent, a token budget for another agent and a token budget for a user) and the live budget progress grouped by scope (Tenant, Agent, then User), with the token budget of one agent at its limit](../screenshots/ui/71-budgets-limits.png)

**What you can do here:** define currency or token budgets for a tenant, user or agent, set the alert threshold and follow live spend against the limit. The progress panel groups the budgets by scope (Tenant, `Agent: <name>`, then one group per user) and shows the tag "Next call blocked" with the reason for a token budget whose next model call would be refused before the limit is reached (one is, here: the token budget of the returns agent; the other cards read "Within limit"). Each progress card has a descriptive title ("Tenant monthly, 50,000,000 tokens"), the figures used, remaining and period, and an **Estimated next call** line (computed from the agent definitions with an assumed typical conversation, not measured) ending with "N of M agents are blocked". See [Billing and pricing](../core/billing-and-pricing.md#pre-flight-check-and-holds-a-budget-can-block-before-it-is-breached).

#### 72. Security audit

![Security audit trail with the filters (user, events shown, event type), the Hide sign-ins switch on, the line saying how many events the filters hide and the table with tenant mode changes, a user access change, access profile creations and background action decisions](../screenshots/ui/72-audit-trail.png)

**What you can do here:** review sign-ins, lockouts, MFA events, tenant changes, user access changes, tool approvals, pricing changes and background action decisions, filter by user (a searchable list of the tenant's users), by event type, choose how many events to show and hide the successful sign-ins with **Hide sign-ins** (on by default; failed sign-ins and lockouts always stay visible, and the line above the table says how many events the filters hide). The image shows tenant mode changes, a user access change, access profile creations and background action decisions. The Actor column names the person (or the login for a sign-in); a sign-in with no known user or login reads **Unknown**, and an event nobody caused reads **System**. Passwords, codes and tokens are never recorded.

#### 97. Budgets: edit dialog

![Edit budget dialog with the user scope, agent scope, metric, period, limit, currency, consumption alert, the execution policy note and the delete, active and save controls](../screenshots/ui/97-budgets-dialog.png)

**What you can do here:** scope a budget to the tenant, a user or an agent, choose its metric (financial cost or tokens) and period, set the limit and the alert threshold, or deactivate and delete it. Tenant, user and agent scopes compose: the most restrictive limit prevails.

#### 98. Security audit: sign-ins shown

![Security audit trail with Hide sign-ins switched off, so the successful sign-ins appear among the events](../screenshots/ui/98-audit-all-events.png)

**What you can do here:** show every event, including the successful sign-ins that [the default view](#72-security-audit) hides.

#### 103. Runs: every user of the tenant

![Administration, Governance, Runs: the Agent Runs filter bar with an extra User filter and a list of the runs of every user, with agent, user, message, state, time, duration, cost, Open chat and View trace](../screenshots/ui/103-admin-runs.png)

**What you can do here:** review the runs of every user of the tenant (filter by user, agent, state, period and model) and open any trace. The entry is shown only to a profile that holds `lari.runs.read_all`; each list request is recorded in the security audit as `RunHistoryListed`.

#### 134. Access profiles

![Access profiles screen: the four built-in profiles with a Built-in tag and the custom profiles, with their description, permission count, user count and last update, and the New access profile button](../screenshots/ui/134-access-profiles-list.png)

Built-in profiles are read-only; custom ones are edited, cloned or deleted. The Users column counts the people who hold a profile.

#### 135. Access profile editor

![Access profile editor with a name and description with counters, a permission search and one section per permission area with a Select all checkbox](../screenshots/ui/135-access-profiles-editor.png)

The checklist comes from the host: labels, descriptions and areas are not written in the console. Host-level permissions are granted to people, not to profiles.

#### 136. Review access profile changes

![Review changes step of the access profile editor listing the added and removed permissions and how many users the change applies to](../screenshots/ui/136-access-profiles-review-changes.png)

Added and Removed are told by a symbol and by words, not by colour alone. A warning appears when the change takes access from the signed-in person.

#### 137. Access profile: used by

![Access profile editor with the Used by panel listing the users that hold the profile](../screenshots/ui/137-access-profiles-used-by.png)

A profile that is used cannot be deleted: the panel says by whom.

#### 138. Delete guard

![Delete access profile dialog for a profile that is in use, listing its users and a disabled Delete button](../screenshots/ui/138-access-profiles-delete-guard.png)

Remove the profile from these users and agents first: Delete stays off while anything refers to it.

## Header, account and preferences

The signed-in user at the top right of every header, the account menu, the Preferences screen, the connection indicator and the agent choice of the chat.

#### 109. Account menu

![Chat home with the account menu open at the top right: the signed-in name, a synthetic e-mail address, the tenant and role, then Preferences, Administration and Sign out](../screenshots/ui/109-header-account-menu.png)

**What you can do here:** open **Preferences**, go to **Administration** (only shown to a user who may open it) or **Sign out**. The same menu sits at the top right of the chat header and of every page header (a page also offers **Back to home**); the sidebar no longer carries a profile card. See [Header, account menu and preferences](index.md#header-account-menu-and-preferences).

#### 110. Preferences

![Preferences screen with the cards Profile, Password, Appearance, Chat and Regional format](../screenshots/ui/110-preferences.png)

**What you can do here:** change your display name and password (kept on the server), and the settings of this browser: theme (system, light, dark), screen density, message text size, motion, the chat display mode and send key, and the regional format. Display settings apply at once and need no saving.

#### 111. Preferences, dark theme

![Preferences screen in the dark theme](../screenshots/ui/111-preferences-dark.png)

The same screen in the dark theme; the stored theme `lari.theme-mode` is `dark`.

#### 112. Preferences on a phone

![Preferences screen at phone width: the cards stacked in one column](../screenshots/ui/112-preferences-phone.png)

At phone width the cards stack in one column and the segmented choices keep their size.

#### 113. Chat header: title only

![Chat header of an open conversation: the conversation title, a quiet green connection dot and the account button](../screenshots/ui/113-chat-header-title.png)

The chat header shows only the conversation title, the connection dot and the account button; there is no agent chip (the agent and the chat display settings are in the composer, next to the message box).

#### 114. Connection indicator: connecting

![Chat header with a hollow ring and the word Connecting next to the title](../screenshots/ui/114-chat-connection-connecting.png)

Connecting and reconnecting show a ring and the word. The connected state is a filled dot whose word stays for screen readers and the tooltip.

#### 115. Connection indicator: offline

![Chat header with a slashed dot, the word Offline and a Reconnect button next to the title](../screenshots/ui/115-chat-connection-offline.png)

A dropped connection is a slashed hollow dot with **Offline** and a **Reconnect** button, so the state is never told by colour alone. The wrapper is a polite status region, so a change is announced without moving focus.

#### 116. Composer with the agent selector

![The message box of an open conversation with the attach button, the compact agent selector and the chat display settings button in one toolbar row, and the send button at the end](../screenshots/ui/116-chat-composer-agent-selector.png)

**What you can do here:** choose the agent of the conversation from the compact selector in the composer (**Automatic** is the host's default agent), and open the chat display settings with the sliders button beside it (image 117). Image 7 shows the open agent list.

#### 117. Chat display settings in the composer

![Chat display settings popover opening upward from the composer toolbar with the Default and Debug display modes](../screenshots/ui/117-chat-settings-popover.png)

**What you can do here:** choose how agent work appears in the conversation, from the button next to the message box: **Default** (compact activity groups) or **Debug** (reasoning, tool calls and results as separate cards).

## Sidebar, responsive layout and dark theme

The shell on its own, at phone and tablet widths and in the dark theme.

#### 73. Tenant switcher

![Administration sidebar with every group expanded and the tenant select open, listing the tenants the user can reach](../screenshots/ui/73-sidebar-tenant-switcher.png)

**What you can do here:** on a multi-tenant host, switch between the tenants you have access to; the data on every page then belongs to the chosen tenant. A single-tenant host shows no select. Tenants are created and granted on the [Tenants](#61-tenants) screen.

#### 74. Dark sidebar

![Administration page in the dark theme with the grouped navigation menu in the sidebar](../screenshots/ui/74-sidebar-dark.png)

**What you can do here:** use the dark theme with the same navigation: the wordmark, the Workspace, Knowledge & AI (one flat list) and Administration groups (collapsible Platform setup and Governance sections), and the way back to the home page.

#### 75. Tablet: chat

![Chat on a tablet-width screen with an expanded activity of a memory save and a knowledge search and a menu button](../screenshots/ui/75-responsive-chat-tablet.png)

**Tablet:** the conversation uses the full width and the sidebar opens from the menu button; the header also offers a compact New conversation button, so a new conversation does not need the drawer.

#### 76. Phone: chat navigation

![Chat navigation drawer on a phone-width screen with the conversation list and the signed-in user](../screenshots/ui/76-responsive-chat-phone.png)

**Phone, chat:** the conversation list and the user menu open as a drawer over the chat.

#### 77. Phone: a table as cards

![Users in the admin console on a phone-width screen: one stacked record per user with the name and address, the status, the access profiles and the edit action](../screenshots/ui/77-responsive-admin-users-phone.png)

**Phone, administration:** a list turns into stacked records (name and address, the status, each column as a labelled line, and the actions), so nothing needs a horizontal scroll; every list of the console follows the same rule ([Adaptive lists](adaptive-lists.md)), and controls are 44 px tall up to 768 px.

#### 78. Phone: administration menu

![Application navigation drawer opened on a phone-width screen](../screenshots/ui/78-responsive-admin-menu-phone.png)

**Phone, administration:** the navigation opens as a drawer.

#### 79. Dark: chat with a tool call

![Chat with an expanded tool call in the dark theme](../screenshots/ui/79-chat-tool-call-dark.png)

The dark theme follows the system setting or the toggle in the header and is remembered in the browser.

#### 80. Dark: run trace

![Run trace in the dark theme](../screenshots/ui/80-runs-trace-dark.png)



#### 81. Dark: agent catalog

![Agent catalog in the dark theme](../screenshots/ui/81-agents-list-dark.png)



#### 82. Dark: system status

![System status in the dark theme](../screenshots/ui/82-system-status-dark.png)



#### 122. Sidebar: Platform setup and Governance

![Sidebar with Administration open: Users, Integrations and Analytics, Platform setup collapsed, and Governance open with Access profiles, Budgets, Audit and Runs; Knowledge & AI is collapsed](../screenshots/ui/122-sidebar-platform-setup.png)

The groups of the sidebar open and close on their own: here **Platform setup** is collapsed and **Governance** is open with Access profiles, Budgets, Audit and **Runs** (all users' runs). Agent Runs of the own user stay under Knowledge & AI.

## Dashboards in Grafana

The eight provisioned dashboards, the data sources and one trace of the optional observability stack (Grafana on 127.0.0.1:3001), over a recent time range. See [Observability](../observability/index.md#dashboards).

#### 123. Grafana: Environment overview

![Grafana dashboard Environment overview: panels over a range of 95 minutes](../screenshots/ui/123-grafana-overview.png)

Dashboard **Environment overview** (`lari-overview`): "Is it fine" on one screen: API reachability, failure and error ratios, cost, runs and latency. See [Dashboards](../observability/index.md#dashboards).

#### 124. Grafana: Agents and runs

![Grafana dashboard Agents and runs: panels over a range of 95 minutes](../screenshots/ui/124-grafana-agents.png)

Dashboard **Agents and runs** (`lari-agents`): Runs by outcome and duration, load and failure ratio by agent, tool calls, approvals, delegation and the slow or failed runs. See [Dashboards](../observability/index.md#dashboards).

#### 125. Grafana: Models and cost

![Grafana dashboard Models and cost: panels over a range of 95 minutes](../screenshots/ui/125-grafana-models.png)

Dashboard **Models and cost** (`lari-models`): Cost, tokens and cache by model, latency by provider, generation cost and budget outcomes (amounts per currency, never added). See [Dashboards](../observability/index.md#dashboards).

#### 126. Grafana: RAG and memory

![Grafana dashboard RAG and memory: panels of the last 30 minutes](../screenshots/ui/126-grafana-rag.png)

Dashboard **RAG and memory** (`lari-rag`): ingestion, search latency and entity extraction panels, with the rows Stores, Memory, Memory retrieval and Cost of retrieval collapsed below. In the range shown nothing was ingested, so most panels are empty or zero. See [Dashboards](../observability/index.md#dashboards).

#### 127. Grafana: API and platform

![Grafana dashboard API and platform: panels over a range of 95 minutes](../screenshots/ui/127-grafana-api.png)

Dashboard **API and platform** (`lari-api`): 5xx ratio and latency by route, rate limiting, authentication, live connections and the .NET runtime. See [Dashboards](../observability/index.md#dashboards).

#### 128. Grafana: Infrastructure

![Grafana dashboard Infrastructure: panels over a range of 95 minutes](../screenshots/ui/128-grafana-infra.png)

Dashboard **Infrastructure** (`lari-infra`): Containers: restarts, OOM kills, CPU and memory against the limit, Neo4j, Redis and Prometheus, the log sink and the telemetry volume. See [Dashboards](../observability/index.md#dashboards).

#### 129. Grafana: Logs and traces

![Grafana dashboard Logs and traces: panels over a range of 95 minutes](../screenshots/ui/129-grafana-logs.png)

Dashboard **Logs and traces** (`lari-logs`): Error and warning log lines by template, source and code, the lines of one run and the Tempo searches. See [Dashboards](../observability/index.md#dashboards).

#### 130. Grafana: Rightsizing

![Grafana dashboard Rightsizing: panels over a range of 95 minutes](../screenshots/ui/130-grafana-rightsizing.png)

Dashboard **Rightsizing** (`lari-rightsizing`): per container the average, p95 and peak of CPU and memory, with the rightsizing table that holds a suggested request and limit. On a Compose stack the tiles that need Kubernetes stay empty. The range shown holds only a few hours of history, and the last columns of the table are cut at the panel edge in the image. See [Dashboards](../observability/index.md#dashboards).

#### 131. Grafana: data sources

![Grafana data sources list with Loki, Prometheus (default) and Tempo](../screenshots/ui/131-grafana-datasources.png)

The three provisioned data sources: Loki (logs), Prometheus (metrics, the default) and Tempo (traces). They are provisioned from files and cannot be edited in the UI.

#### 132. Grafana: data source health

![Prometheus data source page after Test: a green notice that the Prometheus API was queried successfully](../screenshots/ui/132-grafana-datasource-health.png)

**Test** on a data source only reads: a green notice says the source answered. The same check exists for Loki and Tempo.

#### 133. Grafana: a Tempo trace

![Grafana Explore showing one trace of a run: the API request, the agent run, the model calls and the tool calls as a span tree with timings](../screenshots/ui/133-grafana-tempo-trace.png)

One run as a trace: the `POST api/lari/Runs` request, the `AgentRun`, each `chat` model call and each `ToolCall`. Exemplars and the Logs and traces dashboard link to such traces.

#### 152. Grafana: memory retrieval row

![Grafana dashboard RAG and memory with the row Memory retrieval opened: rerank outcomes, ranking strategy per minute, searches that ran another strategy, tier failures, empty searches, memories per search, the vector queue, the re-embedding runs and the automatic recall at the run start](../screenshots/ui/152-grafana-rag-memory.png)

**What you can see here:** the row **Memory retrieval** of the dashboard `lari-rag` (14 panels) shows how memory search behaves: which ranking strategy ran, whether the rerank worked, which tier failed, how many searches found nothing, the state of the vector queue and of the re-embedding runs, and the automatic recall at the start of a run. In the range shown most of these panels are empty or zero: a panel that says it has no data means that nothing of that kind happened in the range. See [Dashboards](../observability/index.md#dashboards).

## Screenshot script

How to take the gallery again. The numbers, file names and screens below are the whole script: one row per image, in the order of the gallery. The capture is deterministic when the data set is the same, because every image starts from a fresh page signed in as Ada Admin.

0. **One command** (maintainers): `node scripts/screenshots/retake.mjs` signs in with the `LARI_TEST_*` or `LARI_ADMIN_*` variables, takes every image in a safe order into a temporary folder, copies them to `docs/screenshots/ui`, regenerates this page and runs the documentation checks (`--no-copy` only takes them, `--only <scene...>` takes some). The numbered steps below are what it does.
1. Have a running stack with the data described above (a web host and an API: the community stack) and an administrator's throwaway credentials. Install the harness packages: `npm install --no-save --prefix scripts/screenshots playwright-core sharp`.
2. Set `LARI_URL`, `LARI_API`, `LARI_ADMIN_USER`, `LARI_ADMIN_PASSWORD` (and `LARI_STAFF_PASSWORD`, `LARI_MASK` to hide an address, `OUT_DIR`, `CHROME_PATH`) and run the scenes from `scripts/screenshots` with `node capture.mjs [scene...]` (the Grafana scenes also need the local Grafana on port 3001; its admin password is read at run time from the state file of the local stack, or from `GRAFANA_ADMIN_PASSWORD`, and is never printed or written) (see its README). Take the pages first and the chat scenes last: five of them start one real run each and one leaves an approval waiting.
3. Take the images in the order of the table at 1440 x 900 (taller when the page is taller), as the administrator, in a fresh browser context. A dialog image keeps the page behind it. The window size, the theme and the viewport of each row are in the last column. Dark images set the stored theme `lari.theme-mode` to `dark`.
4. Take the first-access image on a fresh API (no user) and the images that need a synthetic or multi-tenant host as the data column says, following the harness README.
5. Review every image for personal data, secrets, clipped columns, duplicate headings, loaders and the right theme, and keep each file under about 250 KB.

| # | File | Screen / route | State to capture | Data it needs | Theme / viewport |
| --- | --- | --- | --- | --- | --- |
| 1 | `01-access-first-access.png` | `/ (no user exists)` | Fresh API, form filled in | None | 1440 px, light |
| 2 | `02-access-sign-in.png` | `/ (signed out)` | Signed out; user name typed and a masked password | Administrator of the live stack | 1440 px, light |
| 3 | `03-access-sign-in-dark.png` | `/ (signed out)` | Stored theme `dark` | Administrator of the live stack | 1440 px, dark |
| 4 | `04-loading-splash-light.png` | `/ (script bundle held)` | The script request is never answered, so only the pre-React splash is on screen | None (the live host page) | 1440 px, light |
| 5 | `05-loading-splash-dark.png` | `/ (script bundle held)` | Stored theme `dark` with a light system colour scheme | None (the live host page) | 1440 px, dark |
| 6 | `06-loading-admin-tab.png` | `/admin/skills` | The list request is held, so the panel loader stays on screen | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 7 | `07-chat-home-agent-selector.png` | `/` | Empty state (no conversation yet), agent selector open | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 8 | `08-chat-streamed-reply.png` | `/` | One question to the automatic agent, reply complete | DefaultAgent on Anthropic `claude-haiku-5-5`, the Lari Docs Support Desk collection | 1440 px, light |
| 9 | `09-chat-thinking.png` | `/` | The model streams reasoning first, then waits (slowed on purpose) | Kept from the synthetic host: the `think:` and `slow:` hooks of the capture patch (`scenes-l.mjs`, scene `chat-thinking-slow`) | 1440 px, light |
| 10 | `10-chat-tool-call.png` | `/` | Docs Assistant selected; one message that saves a memory and searches the documentation | Real run: tools `save_memory` and `search_knowledge_base` on the `Product Docs` collection | 1440 px, light |
| 11 | `11-chat-approval-pending.png` | `/` | Claude Docs Assistant selected; message calls the echo tool that needs approval (inline) | API tool `northwind_order_lookup` (approval required) | 1440 px, light |
| 12 | `12-chat-approval-continuing.png` | `/` | Click on Approve with the approve request held for a few seconds | As above; the decision request was held and never sent, so the approval stays pending | 1440 px, light |
| 13 | `13-chat-long-input.png` | `/` | About 30,000 characters pasted (pages of the Lari.AI documentation), not yet sent | Text of the repository documentation | 1440 px, light |
| 14 | `14-chat-long-input-sent.png` | `/` | The long message sent, scrolled to the badge | Real run of the default agent, which searched the saved file | 1440 px, light |
| 15 | `15-agents-list.png` | `/admin/agents` | Agents tab | Synthetic demo host: seven agents of a fictional shop: the customized host DefaultAgent, a catalog writer, an order summary extractor and four support agents (`seed3.mjs`) | 1440 px, light |
| 16 | `16-agents-hierarchy.png` | `/admin/agents?view=hierarchy` | Hierarchy tab | `Support Triage` delegates to the documentation and operations assistants | 1440 px, light |
| 17 | `17-agents-editor-identity.png` | `/admin/agents` | Edit of Claude Docs Assistant, top of the dialog | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 18 | `18-agents-editor-capabilities.png` | `/admin/agents` | Edit of Support Triage, Identity and model section | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 19 | `19-agents-editor-response-schema.png` | `/admin/agents` | Edit of Contract Extractor, Response schema section open | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 20 | `20-agents-editor-hooks.png` | `/admin/agents` | Edit of Claude Docs Assistant, Hooks section open, Add hook clicked (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 21 | `21-agents-editor-provider-settings.png` | `/admin/agents` | Edit of Claude Docs Assistant, Provider settings section | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 22 | `22-agents-host-agent-editor.png` | `/admin/agents` | Edit of DefaultAgent after one customization | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): the customized DefaultAgent (a customization cannot be made without changing the live data) | 1440 px, light |
| 23 | `23-agents-host-agent-reset-confirm.png` | `/admin/agents` | Click on Reset to default in the editor of DefaultAgent (not confirmed) | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): the customized DefaultAgent | 1440 px, light |
| 24 | `24-runs-history.png` | `/runs?agent=<id>&state=Completed` | A search text, one agent and one state chosen (the filters are kept in the address) | Synthetic demo host: eight plain questions that the administrator asked the shop agents, answered by the offline `local-echo` model (`seed8.mjs`) | 1440 px, light |
| 25 | `25-runs-trace.png` | `/runs/:runId` | Trace of the tool-call conversation | As the tool-call chat | 1440 px, light |
| 26 | `26-approvals-pending.png` | `/approvals` | Pending tab with several waiting requests | Synthetic demo host: four requests of the shop agents that wait for a decision: two refunds (inline approvals) and two shipping notices (background actions) (`seed4.mjs`, `seed5.mjs`) | 1440 px, light |
| 27 | `27-approvals-history.png` | `/approvals` | History tab | Synthetic demo host: five decisions on the requests above and on earlier ones (`seed5.mjs`) | 1800 px, light |
| 28 | `28-approvals-deny-dialog.png` | `/approvals` | Deny on the pending request, reason typed, not submitted | Synthetic demo host: as the Pending image | 1440 px, light |
| 29 | `29-approvals-background-details.png` | `/approvals` | Details of a background action that succeeded (History tab) | Synthetic demo host: a shipping notice that was approved and ran (`seed5.mjs`) | 1440 px, light |
| 30 | `30-rag-collections.png` | `/admin/rag` | Collections tab | Synthetic demo host: one collection, Help center, with three fictional shop documents, embedded by the offline `local-echo` client (`seed2.mjs`) | 1440 px, light |
| 31 | `31-rag-duplicate-notice.png` | `/admin/rag` | The content of an existing document pasted again and indexed | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): adding the same text again on the live collections would index it or change documents that a test depends on | 1440 px, light |
| 32 | `32-rag-policies.png` | `/admin/rag` | Policies tab | Synthetic demo host: one policy template, `Help-center hybrid search` (`seed2.mjs`) | 1440 px, light |
| 33 | `33-memory-governance.png` | `/admin/memory` | Governance tab, tenant policy | Full text, vector (Qdrant) and graph (Neo4j) tiers; the audit trail holds the events of the test round | 1440 px, light |
| 34 | `34-memory-templates.png` | `/admin/memory` | Templates tab | Synthetic demo host: the template `Support conversations` | 1440 px, light |
| 35 | `35-memory-user-memories.png` | `/admin/memory` | User memories tab | Synthetic demo host: six fictional memories of the shop customers (`seed4.mjs`) | 1800 px, light |
| 36 | `36-memory-user-memory-drawer.png` | `/admin/memory` | View on the memory | The live community stack with the fictional memories of the demo user (`live-memories.mjs`) | 1440 px, light |
| 37 | `37-skills-catalog.png` | `/admin/skills` | Catalog | Synthetic demo host: seven built-in skills and the tenant skills `Returns check` and `Shipping updates` (`seed2.mjs`) | 1440 px, light |
| 38 | `38-prompts-catalog.png` | `/admin/prompts` | Catalog | Synthetic demo host: two tenant prompts (`northwind.order-confirmation`, `northwind.return-label`) and the built-in prompts (`seed2.mjs`) | 1440 px, light |
| 39 | `39-rag-graph-entities.png` | `/admin/rag?view=graph&mode=entities` | The entity Qdrant selected | The graph that entity extraction built from the Product Docs and Billing FAQ collections in Neo4j: 91 entities, 371 relationships. Replaces the image of the removed Graph menu screen (the old 39-graph-explorer.png): retake it | 1440 px, light |
| 40 | `40-rag-graph-entities-empty.png` | `/admin/rag?view=graph&mode=entities` | Another tenant (Northwind Europe) with no entities | A second tenant with no entities (the live stack is single-tenant, so this state needs a host or tenant with a graph module and no extraction). Replaces the image of the removed Graph menu screen (the old 40-graph-empty.png): retake it | 1440 px, light |
| 41 | `41-users-list.png` | `/admin/users` | List | Synthetic demo host: five fictional users of the shop; the administrator's address is a test address (`seed1.mjs`, `seed7.mjs`) | 1440 px, light |
| 42 | `42-integrations-api-tools.png` | `/admin/integrations` | API Tools tab | Synthetic demo host: `issue_refund`, `lookup_order` and `send_shipping_notice`, with `example.com` addresses (`seed2.mjs`) | 1440 px, light |
| 43 | `43-integrations-api-tool-activity-execution.png` | `/admin/integrations` | Edit of northwind_notify_team, scrolled to the Activity label and Execution (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 44 | `44-integrations-api-tool-authentication.png` | `/admin/integrations` | New API tool, Bearer token, secret select open | Kept from the synthetic host (a populated, signed-in stack cannot show this state): the live stack has no secret, so the select would be empty | 1440 px, light |
| 45 | `45-integrations-mcp-servers.png` | `/admin/integrations` | MCP Servers tab | Synthetic demo host: one MCP server, `northwind-inventory`, never discovered (`seed2.mjs`) | 1440 px, light |
| 46 | `46-integrations-mcp-transports.png` | `/admin/integrations` | New MCP server, transport select open | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 47 | `47-integrations-mcp-http-form.png` | `/admin/integrations` | New MCP server, HTTP transport, name and URL typed (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 48 | `48-storage-preferences.png` | `/admin/storage` | Whole page | Synthetic demo host: local storage module enabled; no tenant preference stored (the Layout column and the read-only Provider layout table show the base path, tenant folder and store check of `storage-local`) | 1800 px, light |
| 49 | `49-analytics-usage.png` | `/admin/analytics` | Usage tab | Synthetic demo host: the usage of the Northwind Outfitters demo tenant: ten sessions of four agents and five users and a few media generations, written by the runs and the harness rows of `seed4.mjs` to `seed8.mjs` | 1800 px, light |
| 50 | `50-analytics-costs.png` | `/admin/analytics` | Costs tab | Synthetic demo host: the usage of the Northwind Outfitters demo tenant (as the Usage tab) | 1800 px, light |
| 51 | `51-system-settings.png` | `/admin?tab=settings` | Settings tab | Registration on, default role Viewer | 1440 px, light |
| 52 | `52-system-regional.png` | `/admin?tab=regional` | Regional tab | Defaults | 1440 px, light |
| 53 | `53-system-context.png` | `/admin?tab=context` | Context tab | Defaults | 1440 px, light |
| 54 | `54-system-status.png` | `/admin?tab=status` | Status sub-tab of the Status tab | The live stack: MongoDB, Redis, Qdrant, Neo4j, Loki, Prometheus; three providers configured; one approval waiting | 1440 px, light |
| 55 | `55-system-module-needs-configuration.png` | `/admin?tab=status` | Status tab, before any key is saved | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): enabling provider modules without a key | 1440 px, light |
| 56 | `56-system-module-configure-model.png` | `/admin?tab=status` | Configure on Anthropic, model combo open | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): a keyless host; on the live stack the same dialogs would show provider key fields | 1440 px, light (dialog) |
| 57 | `57-system-module-configure-api-version-dark.png` | `/admin?tab=status` | Configure on Anthropic, API version combo open | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): a keyless host; on the live stack the same dialogs would show provider key fields | 1440 px, dark (dialog) |
| 58 | `58-system-module-configure-version-format.png` | `/admin?tab=status` | A custom version typed | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): a keyless host; on the live stack the same dialogs would show provider key fields | 1440 px, light (dialog) |
| 59 | `59-system-module-configure-typed-fields.png` | `/admin?tab=status` | Configure on Anthropic | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): a keyless host; on the live stack the same dialogs would show provider key fields | 1440 px, light (dialog) |
| 60 | `60-system-module-key-saved.png` | `/admin?tab=status` | A throwaway placeholder key saved in the Configure dialog | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): a keyless host; on the live stack the same dialogs would show provider key fields | 1440 px, light |
| 61 | `61-tenants-list.png` | `/admin/tenants` | Tenants tab | Synthetic demo host: the default tenant and three more (one of them suspended), with the demo users (`seed1.mjs`) | 1440 px, light |
| 62 | `62-tenants-add-modal.png` | `/admin/tenants` | Add tenant, display name typed, id left empty | Synthetic demo host: as the tenant list (nothing saved) | 1440 px, light |
| 63 | `63-tenants-access.png` | `/admin/tenants?view=access&tenant=northwind-eu` | Access tab for the default tenant | Synthetic demo host: as the tenant list | 1440 px, light |
| 64 | `64-secrets-list.png` | `/admin/secrets` | List | Synthetic demo host: two throwaway secret names, `northwind-orders-api-token` and `northwind-shipping-api-key`, with no value stored in the image (`seed2.mjs`); provider keys are module settings, not secrets | 1440 px, light |
| 65 | `65-pricing-model-prices.png` | `/admin/pricing` | Model prices tab, Used by agents switched on | Synthetic demo host: the catalog bundled with the host, and the three overrides of `seed4.mjs` (one of them on the offline chat model) | 1440 px, light |
| 66 | `66-pricing-overrides.png` | `/admin/pricing` | Overrides tab | Synthetic demo host: three overrides (`seed4.mjs`) | 1440 px, light |
| 67 | `67-pricing-how-resolved.png` | `/admin/pricing` | How prices are resolved tab | None | 1440 px, light |
| 68 | `68-pricing-override-dialog-chat.png` | `/admin/pricing` | Edit of the local-echo-1 override | Kept from the synthetic host (a populated, signed-in stack cannot show this state; `scenes-l.mjs`): an existing override | 1440 px, light |
| 69 | `69-pricing-override-dialog-media.png` | `/admin/pricing?view=overrides` | Add override, Kind set to Image, scrolled to the per-unit prices (nothing saved) | The live community stack (no override exists; the dialog saves nothing) | 1440 px, light |
| 70 | `70-placeholders-catalog.png` | `/admin/placeholders` | Whole page | Synthetic demo host: three tenant placeholders (`store_name` and `support_hours` with a fixed value, `today` resolved by a tool) | 1440 px, light |
| 71 | `71-budgets-limits.png` | `/admin/budgets` | Whole page | Synthetic demo host: four demo budgets (`seed6.mjs`); the token budget of the returns agent is at its limit | 1440 px, light |
| 72 | `72-audit-trail.png` | `/admin/security-audit` | Whole page; Hide sign-ins on (its default) | Synthetic demo host: the events that the seed scripts caused (tenant, user, access profile and approval changes) | 1440 px, light |
| 73 | `73-sidebar-tenant-switcher.png` | `/admin/users` | Tenant select open | Synthetic demo host: a multi-tenant host (the demo host is switched to the multi-tenant mode for the length of the capture; a single-tenant host shows no tenant select) | 1440 px, light |
| 74 | `74-sidebar-dark.png` | `/admin/users` | Dark theme, groups expanded | Synthetic demo host: the five fictional users of the shop | 1440 px, dark |
| 75 | `75-responsive-chat-tablet.png` | `/` | The tool-call conversation | As the tool-call chat | 820 px, light |
| 76 | `76-responsive-chat-phone.png` | `/` | Navigation drawer open | Five conversations of the capture | 390 px, light |
| 77 | `77-responsive-admin-users-phone.png` | `/admin/users` | List | Synthetic demo host: the five fictional users of the shop | 390 px, light |
| 78 | `78-responsive-admin-menu-phone.png` | `/admin/users` | Navigation drawer open | Synthetic demo host: the five fictional users of the shop | 390 px, light |
| 79 | `79-chat-tool-call-dark.png` | `/` | The tool-call conversation in the dark theme | As the tool-call chat | 1440 px, dark |
| 80 | `80-runs-trace-dark.png` | `/runs/:runId` | The trace of the tool-call conversation | As above | 1440 px, dark |
| 81 | `81-agents-list-dark.png` | `/admin/agents` | Agents tab | Synthetic demo host: as the light Agents image | 1440 px, dark |
| 82 | `82-system-status-dark.png` | `/admin?tab=status` | Status tab | As the light status | 1440 px, dark |
| 83 | `83-system-storage-health.png` | `/admin?tab=status (Storage and health)` | Storage and health sub-tab, Refresh not clicked | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 84 | `84-system-modules.png` | `/admin?tab=status (Modules)` | Modules sub-tab | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 85 | `85-rag-graph-tab.png` | `/admin/rag (Graph)` | Graph tab, the first document selected | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 86 | `86-rag-graph-chunk-drawer.png` | `/admin/rag (Graph)` | A chunk of the first document opened | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 87 | `87-rag-document-editor.png` | `/admin/rag` | A document opened, nothing saved | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 88 | `88-rag-import-dialog.png` | `/admin/rag` | Import clicked, nothing chosen | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 89 | `89-runs-trace-hooks.png` | `/runs/:runId` | The trace of a run of an agent that had four hooks | A run of an agent that the capture creates for the purpose and deletes afterwards | 1440 px, light |
| 90 | `90-runs-trace-expanded.png` | `/runs/:runId` | The search step of the tool-call conversation opened | As the tool-call chat | 1440 px, light |
| 91 | `91-chat-tool-result.png` | `/` | The tool-call conversation, the search step opened | As the tool-call chat | 1440 px, light |
| 92 | `92-agents-editor-governance.png` | `/admin/agents` | Edit of Support Ops, scrolled to the Delegation and Governance and security sections | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 93 | `93-agents-host-agent-editor-default.png` | `/admin/agents` | Edit of DefaultAgent, not customized | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 94 | `94-integrations-api-tool-options.png` | `/admin/integrations` | Edit of northwind_order_lookup, scrolled down (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 95 | `95-integrations-mcp-edit.png` | `/admin/integrations` | Edit of northwind_docs_mcp (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 96 | `96-users-edit-dialog.png` | `/admin/users` | Edit of Dev Patel (nothing saved) | Synthetic demo host: the five fictional users of the shop | 1440 px, light |
| 97 | `97-budgets-dialog.png` | `/admin/budgets` | Edit of the agent currency budget (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 98 | `98-audit-all-events.png` | `/admin/security-audit` | Hide sign-ins switched off | Synthetic demo host: the events that the seed scripts caused, with the successful sign-ins | 1440 px, light |
| 99 | `99-runs-history-search.png` | `/runs?q=...` | Search typed and committed with Enter, agent support-assistant chosen | Synthetic demo host: the runs of the support assistant (`seed8.mjs`); the offline model never delegates, so no row carries the Delegated badge | 1440 px, light |
| 100 | `100-runs-history-phone.png` | `/runs?state=Completed (390 px wide)` | Filters button tapped, State: Completed applied | As the Agent Runs list | 390 px, light |
| 101 | `101-rag-new-collection.png` | `/admin/rag` | New collection, Embedding module select open (nothing saved) | The live community stack with the demo agents, collections and runs | 1440 px, light |
| 102 | `102-memory-audit.png` | `/admin/memory` | Governance, Audit trail tab | Synthetic demo host: the two memory writes of one customer (`seed4.mjs`) | 1440 px, light |
| 103 | `103-admin-runs.png` | `/admin/runs` | Signed in as an administrator that holds the permission lari.runs.read_all | Synthetic demo host: the runs of the support assistant of the administrator and of Chloe Diaz (`seed4.mjs`, `seed8.mjs`) | 1440 px, light |
| 104 | `104-analytics-reprice-dialog.png` | `/admin/analytics` | Reprice interval clicked, nothing run | The usage ledger of the demo agents | 1440 px, light |
| 105 | `105-analytics-recompute-dialog.png` | `/admin/analytics` | Recompute rollups clicked, nothing marked | The usage ledger of the demo agents | 1440 px, light |
| 106 | `106-analytics-export-card.png` | `/admin/analytics` | The Parquet export card at the bottom of the screen, host export on and tenant module not enabled | The usage export module disabled (the default) | 1440 px, light |
| 107 | `107-system-module-configure-mongodb.png` | `/admin?tab=status (Modules)` | Configure on MongoDB, nothing saved | The live community stack (the connection string is never shown) | 1440 px, light |
| 108 | `108-system-module-configure-usage-export.png` | `/admin?tab=status (Modules)` | Modules tab, Configure on Usage export (Parquet), nothing saved | The live community stack, export module disabled | 1440 px, light |
| 109 | `109-header-account-menu.png` | `/` | Menu opened with a click on the name | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light |
| 110 | `110-preferences.png` | `/preferences` | Whole page, nothing changed | Synthetic demo host: the administrator of the fictional shop | 1440 px, light |
| 111 | `111-preferences-dark.png` | `/preferences` | Theme set to dark | Synthetic demo host: the administrator of the fictional shop | 1440 px, dark |
| 112 | `112-preferences-phone.png` | `/preferences` | Whole page | Synthetic demo host: the administrator of the fictional shop | 390 px, light |
| 113 | `113-chat-header-title.png` | `/ (an existing conversation)` | An existing conversation opened from the recent list; no run started | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light |
| 114 | `114-chat-connection-connecting.png` | `/` | The live stream held (its WebSocket never answers) | The live community stack | 1440 px, light (header only) |
| 115 | `115-chat-connection-offline.png` | `/` | The live stream refused (its WebSocket is closed at once) | The live community stack | 1440 px, light (header only) |
| 116 | `116-chat-composer-agent-selector.png` | `/ (an existing conversation)` | Selector closed; no run started | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light (composer only) |
| 117 | `117-chat-settings-popover.png` | `/ (an existing conversation)` | Popover opened with the sliders button in the composer toolbar | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light |
| 118 | `118-system-services.png` | `/admin?tab=settings (Status, Services)` | Status tab, Services sub-tab | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light |
| 119 | `119-system-operations.png` | `/admin?tab=settings (Status, Operations)` | Status tab, Operations sub-tab | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light |
| 120 | `120-system-storage-neo4j.png` | `/admin?tab=settings (Status, Storage and health)` | Neo4j picked in the service picker | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light |
| 121 | `121-memory-nested-tabs.png` | `/admin/memory` | Governance, Agent override picked | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light (top of the page) |
| 122 | `122-sidebar-platform-setup.png` | `/admin/storage` | Administration open with Platform setup collapsed and Governance open | The live community stack; the display name, e-mail address and avatar initials are replaced by a synthetic pair | 1440 px, light (sidebar only) |
| 123 | `123-grafana-overview.png` | `http://127.0.0.1:3001/d/lari-overview?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, default variables | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 124 | `124-grafana-agents.png` | `http://127.0.0.1:3001/d/lari-agents?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, three agents chosen | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 125 | `125-grafana-models.png` | `http://127.0.0.1:3001/d/lari-models?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, default variables | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 126 | `126-grafana-rag.png` | `http://127.0.0.1:3001/d/lari-rag?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), range now-30m to now, default variables | The observability overlay (Grafana, Loki, Prometheus, Tempo) of the live community stack | 1440 px, Grafana dark theme |
| 127 | `127-grafana-api.png` | `http://127.0.0.1:3001/d/lari-api?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, default variables | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 128 | `128-grafana-infra.png` | `http://127.0.0.1:3001/d/lari-infra?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, default variables | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 129 | `129-grafana-logs.png` | `http://127.0.0.1:3001/d/lari-logs?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, default variables | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 130 | `130-grafana-rightsizing.png` | `http://127.0.0.1:3001/d/lari-rightsizing?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), a fixed range of 95 minutes, default variables | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme |
| 131 | `131-grafana-datasources.png` | `http://127.0.0.1:3001/connections/datasources` | List page; the profile picture hidden | The observability overlay (Grafana, Loki, Prometheus, Tempo) of the live community stack | 1440 px, Grafana dark theme |
| 132 | `132-grafana-datasource-health.png` | `http://127.0.0.1:3001/connections/datasources/edit/<uid>` | Test pressed on Prometheus (read-only) | The observability overlay (Grafana, Loki, Prometheus, Tempo) of the live community stack | 1440 px, Grafana dark theme |
| 133 | `133-grafana-tempo-trace.png` | `http://127.0.0.1:3001/explore (Tempo, TraceQL by trace id)` | The newest trace of the API with the most spans (up to 24) in the last three hours | A shared Grafana of a Kubernetes test cluster that holds the same dashboards and is fed by a host built on the framework; the service and agent names are replaced by neutral ones | 1440 px, Grafana dark theme (cropped) |
| 134 | `134-access-profiles-list.png` | `/admin/access-profiles` | The list as the administrator | Synthetic demo host: custom profiles and one user that holds one of them (`seed7.mjs`) | 1440 px, light |
| 135 | `135-access-profiles-editor.png` | `/admin/access-profiles` | New access profile with a name and a description | Custom profiles and one user that holds one of them (live-fixtures.mjs on the live stack, seed7.mjs on the synthetic one) | 1440 px, light |
| 136 | `136-access-profiles-review-changes.png` | `/admin/access-profiles` | Run auditor, one permission added and one removed, Review changes | Custom profiles and one user that holds one of them (live-fixtures.mjs on the live stack, seed7.mjs on the synthetic one) | 1440 px, light |
| 137 | `137-access-profiles-used-by.png` | `/admin/access-profiles` | Run auditor, scrolled to the Used by panel | Custom profiles and one user that holds one of them (live-fixtures.mjs on the live stack, seed7.mjs on the synthetic one) | 1440 px, light |
| 138 | `138-access-profiles-delete-guard.png` | `/admin/access-profiles` | Delete on Run auditor | Custom profiles and one user that holds one of them (live-fixtures.mjs on the live stack, seed7.mjs on the synthetic one) | 1440 px, light |
| 139 | `139-memory-graph.png` | `/admin/memory (Graph)` | Graph tab, Memory map mode, Graph view | Six fictional memories of the demo user (people, a company, places and technologies of an invented workplace) saved through the documentation assistant and extracted into the Neo4j graph (live-memories.mjs) | 1440 px, light |
| 140 | `140-memory-graph-entities.png` | `/admin/memory (Graph, Entities and relations)` | Graph tab, Entities and relations mode | Six fictional memories of the demo user (people, a company, places and technologies of an invented workplace) saved through the documentation assistant and extracted into the Neo4j graph (live-memories.mjs) | 1440 px, light |
| 141 | `141-memory-graph-relations-list.png` | `/admin/memory (Graph, List)` | Graph tab, Entities and relations, List view | Six fictional memories of the demo user (people, a company, places and technologies of an invented workplace) saved through the documentation assistant and extracted into the Neo4j graph (live-memories.mjs) | 1440 px, light |
| 142 | `142-memory-graph-entity-drawer.png` | `/admin/memory (Graph)` | The entity MongoDB opened from the list | Six fictional memories of the demo user (people, a company, places and technologies of an invented workplace) saved through the documentation assistant and extracted into the Neo4j graph (live-memories.mjs) | 1440 px, light |
| 143 | `143-memory-graph-memory-drawer.png` | `/admin/memory (Graph)` | A memory opened from the Memory map list | Six fictional memories of the demo user (people, a company, places and technologies of an invented workplace) saved through the documentation assistant and extracted into the Neo4j graph (live-memories.mjs) | 1440 px, light |
| 144 | `144-memory-graph-test-extraction.png` | `/admin/memory (Graph, Entities and relations)` | A text typed, Test extraction pressed (nothing is saved) | The live community stack; the text is invented. The call is a real extraction call of the tenant's extraction provider | 1440 px, light |
| 145 | `145-memory-policy-ranking.png` | `/admin/memory (Governance, Tenant policy)` | Strategy changed to Reciprocal rank fusion (not saved) | The live community stack; nothing is saved (the form values are changed only to photograph them) | 1440 px, light (scrolled to the section) |
| 146 | `146-memory-policy-retrieval.png` | `/admin/memory (Governance, Tenant policy)` | Rerank and Auto-inject switched on (not saved) | The live community stack; nothing is saved (the form values are changed only to photograph them) | 1440 px, light (scrolled to the section) |
| 147 | `147-memory-policy-embedding.png` | `/admin/memory (Governance, Tenant policy)` | Embedding model typed and Save tenant policy pressed; the server refuses with 409 and nothing changes | The live community stack; nothing is saved (the form values are changed only to photograph them) (the refusal is the real answer of the host) | 1440 px, light (scrolled to the section) |
| 148 | `148-memory-policy-graph-extraction.png` | `/admin/memory (Governance, Tenant policy)` | Extraction provider chosen (not saved) | The live community stack; nothing is saved (the form values are changed only to photograph them) | 1440 px, light (scrolled to the section) |
| 149 | `149-memory-policy-reindex.png` | `/admin/memory (Governance, Tenant policy)` | The card at the bottom of the Tenant policy (nothing started) | A re-embedding run over the memories of the demo user; the vector queue is empty | 1440 px, light (scrolled to the card) |
| 150 | `150-memory-agent-override.png` | `/admin/memory (Governance, Agent override)` | One agent chosen, nothing changed | The live community stack; nothing is saved (the form values are changed only to photograph them) | 1440 px, light |
| 151 | `151-memory-template-editor.png` | `/admin/memory (Templates)` | New policy, customized, tiers and strategy chosen (not saved) | The live community stack; nothing is saved (the form values are changed only to photograph them) | 1440 px, light (dialog) |
| 152 | `152-grafana-rag-memory.png` | `http://127.0.0.1:3001/d/lari-rag?from=now-30m&to=now&kiosk` | Kiosk view (no menu, no profile), range now-30m to now, the row Memory retrieval opened | The observability overlay (Grafana, Loki, Prometheus, Tempo) of the live community stack | 1440 px, Grafana dark theme |
| 153 | `153-memory-graph-failed-jobs.png` | `/admin/memory (Graph)` | A memory saved while the extraction model was unavailable | The live community stack: the extraction model of the tenant was pointed at a model that does not exist for the length of the capture, then put back and the job retried | 1440 px, light |
| 154 | `154-chat-user-question.png` | `/` | One request to the automatic agent that asks it to put two questions first; skipped afterwards | DefaultAgent on Anthropic `claude-haiku-5-5`, which lists the `ask_user_question` tool | 1440 px, light |
