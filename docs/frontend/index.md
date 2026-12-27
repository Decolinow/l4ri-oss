# Frontend architecture and extension contract

![Chat with an expanded tool call and the streamed reply](../screenshots/ui/10-chat-tool-call.png)

*The chat screen of the reference host: an agent run with an expanded tool call. See the [screenshot gallery](screenshots.md#10-tool-call-with-an-activity-label).*

The open source frontend owns the reusable application shell, shared
authentication and tenant context, core workspace, generic administration,
module registry, shared UI and public extension contracts. A product host adds
its own descriptors and domain screens to that shell. It does not maintain a
second implementation of the shell or shared screens.

The source package is [frontend/packages/web](../../frontend/packages/web/README.md) and the reference application is [frontend/apps/oss-web](../../frontend/apps/oss-web/src/main.tsx). Packaging, validation commands and distribution are described in the [frontend README](../../frontend/README.md).

| Page | Scope |
| --- | --- |
| This page | Application root, authentication, chat and trace, module extension contract, shared UI, security rules, adoption checklist |
| [Screenshot gallery](screenshots.md) | 153 screenshots of every screen and state (sign-in, loading, chat, run trace, approvals, each admin screen and dialog, responsive and dark theme) with a navigation map and the screenshot script |
| [Administration screens](administration.md) | The seventeen admin routes, their tabs and subtabs, visibility gates and the API paths each panel uses |
| [Hosting and runtime configuration](hosting.md) | `config.js` and `LARI_API_URL`, development servers and ports, the container image, Compose variables, Kubernetes |
| [Agent editor](agent-editor.md) | The Edit agent dialog: fixed header and footer, section navigation, the one-line host summary with name lists on demand, host-owned fields, inline validation and the unsaved-changes prompt |
| [Form layout system](forms.md) | The shared field, grid, section and footer components, the one control height, the inventory of every form with what was fixed, and the screenshots to retake |
| [Graph explorer](graph-explorer.md) | The shared node-and-link kit (canvas, legend as type filter, filters, detail panel, list view): the neutral model, props, accessibility and size rules, how to add a node kind, the RAG adapter and what the memory graph reuses |
| [Style guide](../../frontend/STYLEGUIDE.md) | Component boundaries, styling rules and accessibility conventions |
| [Design system gallery](../../frontend/apps/gallery/README.md) | Synthetic review app and screenshot capture for the shared components |

## Application root and ownership

`LariApplication` is the one React root for a composed frontend. It owns
`StrictMode`, the shared theme, the top-level error boundary, authentication,
tenant context, route resolution, navigation layout, module registry and
per-module error boundaries. The host supplies one immutable list of module
descriptors. The community reference application supplies `coreFrontendModules`;
another host can append its own catalog to the same list.

`LariApplication` props: `modules` (required), `notFound` (replaces the not-found
screen), `locale` (overrides the tenant locale) and `density` (`comfortable`,
the default with 40 px controls, or `compact` with 32 px controls; applies to the
whole shell through `LariThemeProvider`), `landingPath` (see *Landing route* below), `navigation`
(`persistOpenGroups`, `alwaysOpenGroups`, `homeLabel`: see *Navigation menu options*) and `documentTitleBase`
(the last part of the browser tab title, "Lari" by default: see *Browser tab title*) and `chat` (`getRunHeaders`: see *Chat options*).

The community catalog contains two descriptors:

| Descriptor | Owns | Routes |
| --- | --- | --- |
| `core` | Chat workspace (full-bleed, no sidebar), Agent Runs (run history, in the flat Knowledge & AI group), the Approvals inbox and the application run-event trace | `/`, `/chat/:sessionId`, `/runs`, `/approvals`, `/runs/:runId` |
| `administration` | Shared administration shell and panels | `/admin` and the routes in the [admin route manifest](../../frontend/packages/web/src/app/frontend/adminFrontendRouteManifest.ts) |

The shared Admin routes are settings, users, access profiles, tenants, agents, budgets, pricing (one screen: the price in force per model, with a unit and cost preview on media rows, and the overrides in the units each kind is billed by), access profiles, RAG, integrations, skills, prompts, placeholders, secrets, memory,
storage, analytics and security audit (seventeen; the graph is a tab of RAG; Approvals is a route of the core module, `/approvals`, open to every signed-in user, not an admin route); the [administration page](administration.md)
lists each route, tab and API path. The Settings route also hosts the Regional,
Context and Status subtabs (`/admin?tab=regional|context|status`). Tenant
management is its own route (`/admin/tenants`, in Platform setup; the old
`/admin?tab=tenants` link resolves to it) and requires the `lari.tenants.manage`
permission, for the route and for the menu entry. RAG and storage navigation also depend on the
`admin.category.VectorStorage` and `admin.category.Storage` feature flags, which
the shell derives from the enabled backend module categories. The administration
descriptor has no permission of its own: each menu entry and route is gated by the permission of its screen (see the
[administration page](administration.md#access-and-visibility)), and the built-in Administrator role satisfies every tenant-level one.
The chat shortcut also checks for the explicit permission claim. These UI checks help navigation; the
server must authorize every request independently. Admin panels use
cancellation-aware requests and explicit loading, empty, error and retry states;
destructive actions use shared confirmation components.

The community entry imports Ant Design's reset before `@lari/web/styles.css` and
renders the shared root once. Do not mount another `AuthProvider`, theme,
router-like shell or copy of `coreFrontendModules` around it.

## Authentication and tenant context

The shared `AuthProvider` owns authentication status, profile, access token,
MFA challenge, available tenants, tenant switching, logout and the authorized
`apiFetch` helper. It supports initial administrator bootstrap, local login and
registration, configured Google/GitHub login through a one-time exchange code,
and the MFA verification flow exposed by the API.

The opaque Lari.AI access token is kept in `sessionStorage` for the browser
session. Provider credentials remain on the server. Authenticated requests use
the Lari.AI bearer token; product screens import `useAuth` from the same public
auth entry point used by `LariApplication`, so the host and its modules share
one provider instance.

A session the API does not accept is ended, not left on a stale screen. At
start-up a rejected stored token is dropped and the page asks
`GET /api/auth/status`: when bootstrap is required (for example the API
restarted with empty in-memory state) the first-access page is offered and the
stored tenant is forgotten; otherwise sign-in appears with "Your session has
expired. Sign in again." A 401 with an empty body (how the API rejects an
unknown token) on a later authenticated call (`apiFetch`, run creation,
approval or cancellation) does the same through
`AuthContextValue.expireSession()`; a 401 that carries a message, such as
switch-tenant refusing an inactive tenant, leaves the session alone.

**Start-up requests.** The page asks `GET /api/auth/status` and, when a session
is stored, `GET /api/auth/me` at the same time, and lists the tenants in a third
request of its own, so the first step costs the slowest of them, not their sum.
The calls that need the profile (the user's preferences, the enabled backend
modules and, for an administrator, the module categories) follow once it has
arrived and are also made together. `AuthContextValue.apiFetch` keeps one
identity for as long as the access token is the same: it changes only on
sign-in, tenant switch, `adoptSession`, sign-out or an ended session, and not
when the profile is reloaded. A screen that lists `apiFetch` among the
dependencies of an effect therefore requests its data once at start-up, and
again only for a new session.

`FrontendContext` passes the current tenant id, roles, permissions, enabled
backend module names and optional feature flags to screens and visibility
gates. Tenant/user values in the frontend are context, not authority. Switching
tenants must refresh the authenticated profile and tenant-scoped data rather
than trusting stale screen state. The API and runtime remain authoritative for
tenant access and permissions.

## Header, account menu and preferences

The signed-in user sits at the top right of every header: an avatar and the
display name that open the account menu (`UserMenu`) with **Preferences**,
**Administration** (only when the user may open it) and **Sign out**; the page
layout also offers **Back to home**, and so does the chat when the host names a landing
route (see *Landing route*). The chat header and the page header use the
same component, so the account is always in the same place, and the sidebar no
longer carries a profile card. The chat header shows only the conversation
title, a quiet connection indicator and the account menu; there is no agent chip.
The conversation settings sit with the message box: the composer toolbar holds the
attach button, the agent selector and the chat display settings button (sliders),
with the send button at the far end, and the same row fits a phone (the key hint
truncates first, the buttons are 44 px). On screens narrower than 921 px the
conversation list is off-canvas, so the header also shows the compact
**New conversation** button (`NewConversationButton`, `variant="compact"`).

The connection indicator (`ConnectionIndicator`) is a small dot beside the title.
Connected is a filled dot (the word stays for screen readers and in the tooltip);
connecting and reconnecting are a pulsing ring with the word, and a dropped
connection is a slashed hollow dot with "Offline" and a **Reconnect** button, so
the state is never told by colour alone. It is a polite status region
(`role="status"`, `aria-live="polite"`): a change is announced without taking
focus.

The agent for a conversation is chosen with the compact selector in the composer
(the chat display settings popover next to it holds only the Default and Debug
display modes). **Automatic** names the host's default agent.

`/preferences` (core module, open to every signed-in user) holds the settings that
belong to the person, not the tenant. The defaults and the security rules follow
the maintainers' user-preferences spec, summarised here.

| Section | Setting | Where it is kept |
| --- | --- | --- |
| Profile | Display name (`PATCH /api/auth/me`) | Server |
| Password | Current and new password (`POST /api/auth/me/password`) | Server; never in browser storage |
| Appearance | Theme (system, light, dark), screen density (compact, default, comfortable), message text size, motion | Account (`/api/auth/me/preferences`) and this browser |
| Chat | Agent work (default, debug), send key (Enter, or Ctrl/Cmd + Enter) | Account and this browser |
| Regional format | Format and time zone (the tenant's or the user's) | Account and this browser |

The regional format changes how values are written (dates, numbers, money, time zone), never the words of the interface (Administration screens keep their short date shape in that locale, while their money and numbers keep one Administration pattern): relative time ("8 minutes ago" in Runs, the module list) is always English, through `interfaceRelativeTimeFormat` (`utils/formatting`), so a Portuguese (Brazil) tenant does not see "há 8 minutos" between English labels.

The display settings live in one small store (`userPreferences.ts`,
`lari.preferences-v1`; the chat display mode keeps its older key
`lari.chat.display-mode`) and are applied at once by `PreferenceEffects`: density
and locale reach the antd providers, and the message size and motion are root
attributes (`data-lari-message-size`, `data-lari-motion`) that the stylesheet reads.
Theme **System** follows the operating system live; only an explicit light or dark
is stored. Nothing secret is ever put in browser storage. On a host whose
authentication service does not implement the two account routes (they answer
`404`, `405` or `501`), the Profile and Password cards say "Not available on this
host" instead of failing.

The display settings also follow the account. `ServerPreferencesSync` (mounted
inside the authentication provider) reads `GET /api/auth/me/preferences` after
sign-in and after a tenant switch and applies the document over the browser copy:
the server wins, and a key the server does not have keeps its local value. The
browser copy stays the cache for the first paint and for offline use. When the
server has no document yet, the local choices that differ from the defaults are
saved as the first one. Every later change, theme included, is sent as the whole
document after an 800 ms debounce, so a burst of clicks is one request; the
document holds only the whitelisted display keys, never a secret. A host that has
no preferences route (`404`, `405` or `501`) leaves everything in the browser, and
the Preferences footer says "Not available on this host: display settings are
saved in this browser only"; a failed request says the settings are saved in this
browser only. **Reset display settings** resets the account copy too.

Chat surfaces follow one hierarchy built from tokens (`--surface-card`,
`--surface-inset`, `--surface-line`): the page, the panel, a card on it, and an
inset inside the card, so a block never sits on the same colour as its parent
and dark mode has no white boxes.

## Chat, run events and trace

![Run trace page with the ordered events of one run (the tool step opens in the gallery)](../screenshots/ui/25-runs-trace.png)

*The run trace of the conversation above. See the [screenshot gallery](screenshots.md#25-run-trace).*

The chat's agent selector lists "Automatic" first. Its label names the default
agent and the provider and model the host resolved for the tenant, from the
`resolvedProvider` of `GET /api/lari/agents`: `Automatic — DefaultAgent
(OpenRouter · model)`, or `(no model provider configured)` when no provider is
enabled and configured (the run then fails with `provider_not_configured`).

When a conversation already has messages and the agent chosen in the selector is not the one it has been with, a notice above the
message box says so: the next message goes to the new agent, which reads the earlier messages as history but has its own
instructions and tools, and a long history is compacted (summarised) to fit its context window. The notice has a **Keep** button that
goes back to the previous agent. While an execution of the conversation is still running, it also has **Cancel the running execution**,
which stops that run like the Stop button. Once a message is sent to the new agent the notice goes away; the stored conversation still
shows the agent it started with, and the browser remembers the switch only until the page is reloaded. Limits: the history is never
re-written for the new agent (an earlier answer stays as the other agent gave it), and the compaction of a long history is the one of
[the execution loop](../runtime/execution-loop.md#messages-inside-a-run), so its quality depends on the strategy (`Extractive` drops the
oldest messages, `Summarized` costs one more model call); there is no model selector in the chat, the model comes with the agent.

On the Agents admin screen the agents the host defines are editable per tenant:
a "Defined by the host" tag, a "Customized" tag with the customized fields and
their host defaults, "Reset to default" in the row menu and the editor footer
(`DELETE /api/admin/agents/{id}/override`, with a confirmation naming the agent
and the fields), "Host default: ..." under a customized field, and no delete
(disable it instead). See the [administration page](administration.md).

Chat uses REST for run creation and related requests, and an authenticated
SignalR connection for live run events. The connection uses WebSockets only and
skips the negotiate request (`skipNegotiation: true`, transport `WebSockets`, in `useLari`
and `useRunTrace`): a SignalR connection token is valid only on the replica that issued
it, so a negotiate and the upgrade that follows could land on two replicas of the API.
No session affinity is needed, there is no fallback to long polling or server-sent events,
and the ingress in front of the API must allow WebSocket upgrades. A tool decision arrives
on the same `OnEvent` message as the run event `ApprovalDecided`; the hub sends no other
message. `useLari` owns connection status,
reconnect and resubscription, event sequencing, cancellation and retry timing
for rate-limited run creation. The event reducer combines streamed events into
the chat timeline and safely handles content, tool calls, approvals,
authorization denials, retrieval sources, errors, cancellation and completion;
event types without a handler are ignored. Tool cards show the serialized
arguments and result exactly as the run events carry them; the frontend does
not redact or truncate them, so any redaction or size bound comes from the API
that emits the events. Rate-limited run creation presents a bounded
retry/wait state instead of implicitly sending another request.

The conversation list groups conversations by day (Today, Yesterday, Earlier this week, then by month) and has a search from six
conversations on; each row shows the agent and time, is a real link (so it opens in a new tab) and has a "More actions" menu (Rename,
Pin, Archive, Delete; Delete asks for confirmation). "Load older messages" above the history and "Show more conversations" under the
list appear when the API reports more.

**A paused tool call** (status `pending_approval`) says what is waiting in one sentence above Deny and Approve: "Waiting for your
approval: <label>." when the tool or the runtime wrote a label for the call (`annotationText`, or a plain `annotation`), else
"Waiting for your approval of <Tool name> with <the two most telling arguments>." (for example `aspect ratio 4:5, prompt "..."`).
The arguments are the content of the card, drawn by `ToolArgumentsView`: every argument is a labelled row (`Aspect ratio`, `Prompt`), a
nested object or a list of objects is a small card, a list of texts is a bullet list, a long text takes three lines with **Show more**,
and a value the runtime hid (`***`) reads "Hidden for safety". When the runtime cut a value to fit (`argumentsTruncated`) the card says
"Part of this content was cut" and lists the cut paths (`argumentsTruncatedFields`, for example "Sections › item 3 › Instruction"), and
the cut value ends with "The rest is not shown." A call whose `arguments` is null shows its one-line `argumentsSummary` instead. The
sentence still names the two most telling arguments, and the serialized JSON stays complete under **Technical details** (closed). The
same view is used by the run trace, by the Approvals screen (the **View arguments** button of a pending call, the dialog that collects
statements and the background action drawer) and is exported from `@lari/web/ui` (`ToolArgumentsView`, `ArgumentValue`,
`readToolArguments`, `humanizeLabel`, `describeCutPath`) so a host console can reuse it. Deny and Approve are 44 px high at every width and share the width of the card on a phone. The
conversation history that the server persists while a run pauses still holds an assistant message without text; the card is
the place that says what is waiting, because the web client does not invent persisted message text. Cards of calls that
are not paused (the run trace, finished calls) are unchanged.

The column of an agent action is `minmax(0, 1fr)`, so a long prompt wraps inside the card at 375 px instead of pushing Approve
off the screen (a host that carried this rule in its own stylesheet can drop it).

A run that ends in `RunFailed`, `BudgetExceeded` or `ContextLimitExceeded`
leaves the assistant turn in a failed state: the activity card shows the
reason instead of the last lifecycle text, the group badge reads "Failed", and
a notice under the reply shows the reason with a Retry button that sends the
same question again in place of the failed turn. The hub client sends only the
bearer token (`withCredentials: false`), because the API's hub CORS policy is
not credentialed. When the hub subscription ends without a terminal event,
`useLari` reads `GET /api/lari/runs/{id}/events` and applies what it finds;
when the hub refuses the subscription, the run is ended as failed with a
message, so the composer is never left in a busy state.

The last answer has "Ask again", and every message sent has "Edit message". Both
replace what is stored, through
`POST /api/lari/sessions/{id}/history/discard`: "Ask again" discards the last
turn and sends its question again, leaving the draft in the composer. "Edit
message" brings the text and files back to the composer, under a notice with
"Cancel edit"; nothing is removed until it is sent, and sending it discards that
turn and everything after it first. When the discard is refused nothing is sent.

The owner of a conversation can rate an answer as good or bad
([feedback API](../api/index.md#put-apilarisessionsidrunsrunidfeedback)); the history returns the rating as `feedback`. An
answer that stopped part-way because the model connection dropped has a Continue button, which asks the model to carry on
from the saved text.

Reasoning deltas are kept in separate `thinking` timeline items; they do not
feed the final answer text. Chat defaults to a compact conversation view: each
agent reply separates the surrounding work into a collapsed activity group.
Expanding a group shows reasoning, lifecycle updates, tool calls and results,
and delegations in sequence. The chat display settings also provide a debug
mode that renders each activity as its own card. The preference is stored in
the browser's `localStorage` under `lari.chat.display-mode` (`default` or
`debug`). Tool authors can set `ToolDescriptor.Annotation` to a
plain-language label template; `${parameterName}` placeholders are filled from
the invocation arguments for the activity summary; without one the chat shows
`Using <tool name>`. Administrators set the same label for managed API tools and
MCP tools in the "Activity label" field of the API tool dialog and of each
discovered MCP tool (Administration, Integrations); see
[Activity annotation](../core/tools-hooks-placeholders.md#activity-annotation). Attachments use the
upload/run API contract; a message has 10 attachments of at most 25 MiB each (constants in
[LariChat.tsx](../../frontend/packages/web/src/pages/ChatPage/LariChat.tsx)) and no small
character cap: see [the composer and long messages](#the-composer-and-long-messages).
Markdown and retrieval-source rendering stay in shared chat components. The
theme mode is stored in `localStorage` under `lari.theme-mode`.

### Picture attachments in the composer

When `GET /api/lari/chat/limits` reports `imageUpload.enabled`, the attach button, a drop and a paste also take PNG, JPEG and WebP
files. A picture is not sent to `/api/FileUpload/parse`: it goes to [`POST /api/lari/media/uploads`](../api/index.md#post-apilarimediauploads)
and stays in the composer as a thumbnail chip with a remove button (the object URL of the chosen file; released when the chat
unmounts). The limit is the host's `maxBytes`, checked before the upload; the host's refusals (not an image, too small, animated,
quota) are shown in plain words and a `429` shows the same countdown as other uploads. A message carries one picture
(`MAX_IMAGES_PER_MESSAGE`) next to its text attachments (still at most 10), may consist of the picture alone, and sends its id as
`mediaIds` on `POST /api/lari/runs`; the id stays on the message so a retry sends the same picture. Without `imageUpload` the picker
is unchanged. The server side is in [Chat image attachments](../runtime/chat-image-attachments.md).

### Media in messages (`MediaViewer`)

The client side of chat media: the message part, the viewer and download. It reads the
[user media routes](../api/index.md#user-media-apilarimedia) of the API; a host that registers no media store answers them `404`, so
the viewer shows the **error** state, and a history without media parts renders without one.

- **Message part.** A history message may carry optional `mediaParts` (an array, or a JSON string, either at the top level
  of the message or under `metadata.mediaParts`, which is a string-valued dictionary on the server). Each part is a
  `MediaPart`: `mediaId`, `kind` (`image`, `video`, `audio`, `file`), `contentType`, `sizeBytes`, optional `fileName`,
  `width`, `height`, `durationSeconds`, `posterMediaId`, plus `expiresAt` and `state` (`available`, `expired`, `deleted`).
  `reconstructHistory` maps every valid part to a timeline item of the new kind `media`; a malformed part is dropped.
  Bytes are never part of a message.
- **Viewer.** `MediaViewer` (exported from `@lari/web/ui`) renders one part: an image that opens in a lightbox with zoom
  (fit, 200 %, 300 %), a `<video controls playsinline preload="metadata">`, an `<audio controls>`, or a file chip. States:
  loading, available, expired, deleted and error (with **Retry**). Available media shows an "Expires in N days" label and a
  **Download** button.
- **Access.** The elements cannot send an `Authorization` header, so the viewer asks the client for a short access and gives
  the URL to the element (`POST api/lari/media/{mediaId}/access` with `{ "disposition": "inline" | "attachment" }`, answer
  `{ "url", "expiresAt" }`; a relative `url` is resolved against the API base URL, only `http(s)` is accepted). Download asks
  for an `attachment` access and follows the URL with an anchor. An expired or deleted part (or one past `expiresAt`) makes no
  request; HTTP 410 on the access call reports deleted when its code is `user_media_deleted` and otherwise expired. HTTP 404 means deleted or not yours. If the element fails to load (the
  access is short-lived), the viewer asks once more before it shows the error. `MediaAccessClient` is the typed, mockable
  interface (`requestAccess`, `deleteMedia` for `DELETE api/lari/media/{mediaId}`); the viewer confirms deletion and displays its deleted state after success. The optional `onDeleted` callback lets the host update its state. The chat builds the default client from the
  signed-in session.
- **Labels and host control.** Every string is English and lives in `defaultMediaViewerLabels`. A host replaces any of them with
  the `labels` prop or, for the viewer inside the chat, with `MediaViewerProvider` (`labels`, and optionally its own `client`)
  around the application.
- **Accessibility.** The image button, zoom buttons, download and retry are real buttons with labels; the lightbox is a
  `LariModal` (Tab wrap, Escape, focus returns to the opener) and its scroll area is focusable so the arrow keys pan a zoomed
  image; the state area is a polite status region; no colour carries meaning alone.

### Results published into the conversation (`useSessionChannel`)

A host module that runs a long job puts the result into the conversation with
`IConversationMessagePublisher` (see [Publishing into a conversation](../runtime/conversation-publisher.md)); the open chat shows it
without a reload.

- **Channel.** While a conversation is open, `useSessionChannel` opens its **own** hub connection to `/hubs/lari/runs` (same WebSocket-only
  settings as the run connection, which is busy following a run), calls `SubscribeSession(sessionId, cursor)` and listens to
  `OnSessionEvent`. It resubscribes after a reconnect with the last cursor, calls `UnsubscribeSession` and closes when the conversation
  changes, and retries a failed start three times (every 15 s) before it stays `offline`. A host without the channel (an older API) is
  `offline` and the chat is unchanged.
- **Messages.** A `MessageAppended` event is a message in the shape of one history item. The chat appends it to the timeline once (by id)
  through `reconstructHistory`, so its `mediaParts` become `media` items shown by `MediaViewer`. The cursor is the largest `sequence` the screen
  shows; the chat tells the hook after it loads a history. Only messages with a `correlationId` (published ones) are delivered: the run
  stream owns every other message.
- **Progress card.** `MediaJobProgress` events become a `MediaJobProgressCard` under the messages: the stage (friendly names for `queued`,
  `intake`, `voice`, `lipsync`, `compose`, `publish`, `deliver`; any other stage is shown as sent), a native `<progress>` bar (indeterminate when
  `percent` is unknown) and the host's note, announced politely. A report with a lower `revision` than the one shown is ignored. The card goes
  away when a message whose `correlationId` is the job id arrives, or on `succeeded`; a `failed` or `canceled` job stays with a **Dismiss**
  button. A running job that has sent no report for 15 minutes (`JOB_STALL_AFTER_MS`; the hook option `jobStallAfterMs` changes it, zero turns it
  off) is shown as **stalled**: the bar and the Cancel button go, the card says the job stopped reporting and offers **Dismiss**, and `hasActiveJob`
  turns false so the polling fallback stops. The age of a report is counted from the server's `at` stamp on the wire (never later than the moment
  the screen received it), so a snapshot replayed after a reconnect keeps its real age. A newer report revives the card; a dismissed job does not
  come back from an older replayed report. After every (re)subscription the reports it replays are reconciled with the jobs held: the higher
  revision wins, and a job the replica reached does not know is kept and left to the stall rule. A host can supply `onCancel` to show a Cancel button on a running job and handle the cancellation request (in the shell, `LariApplication` `chat.onCancelMediaJob(jobId, sessionId)`; the host owns the endpoint). Strings are English in `defaultMediaJobLabels` and a host replaces any of them (and renames a stage) with `jobLabels` of
  `MediaViewerProvider` or the `labels` prop of `MediaJobProgressCard`.
- **Polling fallback.** When a job may be running, the hook reads
  `GET api/lari/sessions/{id}/history?after={cursor}` every 5 s while the tab is visible (one immediate read when it becomes visible again;
  nothing while hidden) and handles the published messages it finds. A job may be running while a progress card is shown in the `running`
  state, or until `pollUntil` (the chat sets it to ten minutes after one of its runs ends, because it cannot know otherwise that a module
  started a job). Polling also runs while the channel is live to cover events published on another replica.
- **Hook and exports.** `useSessionChannel` is internal to the chat page; `@lari/web/ui` exports `MediaJobProgressCard`,
  `defaultMediaJobLabels` and the types `MediaJobLabels`, `MediaJobProgress`, `MediaJobState`.

### The composer and long messages

The composer is one box: a native, auto-growing text area (`ComposerInput`) of two rows that grows to ten and then scrolls, a
toolbar with the attach button and the send button, and one focus ring around the whole box (the text area itself draws none, so
the ring is never doubled; a forced-colors outline is added for high-contrast modes). Padding, radius, line height and font size
come from the shared tokens, and the dark theme only changes colours.

- **Keys.** Enter sends, Shift+Enter adds a line break. An Enter that confirms an input-method composition (Japanese, Chinese,
  Korean, accents; reported as `isComposing`, `keyCode` 229 or between `compositionstart` and `compositionend`) never sends.
- **No cap.** There is no `maxLength`. The old 32,000-character limit is gone from the page and the host
  ([Long input as a file](../runtime/long-chat-input.md)); the only limit is the host's `Lari:Chat:MaxInputCharacters`
  (5,000,000), which answers `413` with a message that the chat shows as the error of the send.
- **Paste.** A paste of any length stays in the box. A value over 20,000 characters is not measured on every change (the box is
  simply given its tallest height), so a large paste does not stall the page (1,000,000 characters settle in about 200 ms in a
  desktop browser). A pasted or dropped **file** goes through the same upload as the attach button.
- **Counter and notice.** Nothing extra is shown for an ordinary message. From 8,000 characters (two thirds of the host's inline limit when that is lower) a line under the box shows
  "N characters · about M tokens · over 12,000 it is attached as a file" (formatted with the tenant locale); past the inline limit it
  adds "Long text is attached as a file for the agent" in a polite live region (`role="status"`, present before its text appears so
  screen readers announce it); over the host's absolute limit (`Lari:Chat:MaxInputCharacters`) the same region says "This message is
  over the limit of N characters and cannot be sent" and the Send button is disabled, so the host's `413` is not waited for. The
  counter and the note are added to `aria-describedby` of the text area only while they are shown. The limits are read once when the chat opens
  from `GET /api/lari/chat/limits`; 8,000 and 12,000 are the defaults in `features/chat/longInput.ts` and stay in use only until that answers or when it fails (12,000 is the default of `Lari:Chat:InlineInputCharacters`); the create-run response repeats the inline limit.
- **Sent messages.** A message of more than 1,200 characters or twelve lines is shown collapsed (eight lines) with "Show more" /
  "Show less" (`aria-expanded`, `aria-controls`); a text over 20,000 characters is shown as plain text, not through the Markdown
  parser. When the host saved the message as a file, a badge shows "Saved as file", the file name, the characters and the lines
  (or "Saved as file, agent saw only the start" when the agent had no file tool). After a reload the history carries only the
  preview, and "Show more" reads the saved text from `GET /api/lari/Sessions/{id}/large-inputs/{fileId}` once (one read at a
  time: a second press joins the one in flight), so a long conversation does not keep every long text in the page. The
  saved text is the one file the agent reads: its line endings are normalized and very long lines are wrapped, and the chat
  says so under an expanded message. Retry of a failed run sends the saved text, not the preview.
- **Very long messages.** An expanded message puts at most **200,000 characters** into the page, in one text node, with "Showing
  the first 200,000 of N characters"; "Download full text" saves the whole text as a file (a blob made in the browser) and "Copy"
  puts it on the clipboard. The line count and token estimate of a message are computed once per message (memoized), not on
  every render, so a 5,000,000-character message does not freeze the tab.
- **Failures and states.** After a failed read, a "Retry" button appears next to the error; collapsing the message clears the
  error. When the file is gone (the host's retention removed it; the history says `expired`, or the read answers `404`) the
  message explains that the full text is no longer available instead of showing an error, and the badge reads "Saved as file,
  no longer available". When the saved file changed after it was sent (`modifiedSinceSent`) a notice says "This file was
  modified after it was sent."
- **The badge is the host's, not a guess.** The create-run response reports whether the message was saved, its file name and
  size and its delivery (a CLI agent can be `CliAttachment` or `PreviewOnly`), and the host's own `InlineInputCharacters`
  (`inlineInputCharacters`); the composer already follows the host's limits before the first send, from `GET /api/lari/chat/limits`.

Reopening a conversation rebuilds each assistant reply from
`GET /api/lari/Sessions/{id}/history` (the persisted text) and
`.../history/events` (tool calls, delegations and activity, folded through the
live reducer by `reconstructHistory`). A turn that calls a tool is stored as
several assistant messages that share one `runId`: the tool round, usually
without text, and the final reply. The event log belongs to the run, not to one
message, so the run is replayed onto the last assistant message of the run only;
an earlier message of the same run is dropped when it has no text or its text is
already in the replay, and is kept otherwise. Without this, a reloaded
tool-call turn showed the activity card and the reply twice. A run that ended
without an answer (failed, stopped, over a limit) saved only the question, so
its turn is rebuilt from the events; a failed turn that was retried is shown
once.

The chat also follows what it did not start. After loading a conversation it
asks `GET .../active-run` and follows that run; `RunStarted` on the session
channel does the same for a message sent from another tab; a send refused with
`conversation_busy` keeps the draft and shows the run in the way. A card of a
background action that is not finished is refreshed from the run's events every
five seconds, because the run's live subscription has already ended.

Layout notes for the chat page and the tool views: the chat header keeps the
title, the connection dot and the header buttons on one line on narrow screens
(the title block shrinks with an ellipsis, the button group does not), and the
agent selector in the composer can shrink too; the parameters
block of a tool call keeps a dark code surface in both themes, so its card
header and copy button use the light code ink instead of the theme text colour;
and the agent topology (the Delegation hierarchy tab of the Agents screen) clips a long agent description to one line with the full
text in a tooltip instead of widening the page. Guard tests read
`App.css` for these rules (`tests/ui/design-system/theme`,
`tests/ui/features/admin-agents`).

### Nested tabs (second-level tab bar)

Tab bars go through `LariTabs` (the Approvals inbox still uses antd `Tabs` directly). The component has two levels, set with `level`:
`primary` (the default) is the underlined bar of a page or section; `secondary` is the bar of a tab group that is shown inside
the panel of another tab. A secondary bar is compact (32 px pills, 13 px text, 4 px apart), draws no rule of its own so the
outer bar's line is the only one, fills the open tab with the primary tint and has no ink bar. It is pulled left by its pill
padding so the first label sits on the same left edge as the outer tab and the content under it. The geometry lives in
`design-system/components/LariTabs.css` and follows the antd theme variables, so it is the same in the light and the dark
theme. Rhythm: 16 px between a bar and its panel, 12 px between a secondary bar and its panel; a bar with no panel content
(the caller shows the panel) has no margin of its own and the parent `Flex` gap (use `middle`, 16 px) spaces it. On a phone
(575 px and below) the tabs are 40 px high and the optional `extra` content of the bar (a button that belongs to the whole
group, such as Copy support report) drops to its own row under the tabs instead of covering them. A new screen that puts tabs
inside a tab passes `level="secondary"`; the System status tabs (under System, Status) and the Memory policy tabs (under Memory,
Governance) are the two current cases, and the System, Memory, RAG and Integrations section bars were moved from antd `Tabs` to
`LariTabs` so they share the primary geometry.

`LariTabs` unmounts the panel of an inactive tab when it carries panel content. A screen whose panel holds
state of its own (the search and sort of a table) passes `keepMounted`: a panel that has been opened then stays in
the page, hidden, and keeps that state across a tab switch. The Agents screen (`?view=agents|hierarchy`) and the
Tenants screen (`?view=tenants|access`, plus `?tenant=` for the Access tab) use it; their views are read and
written by `readAgentsView`/`agentsViewPath` and `readTenantsView`/`tenantsViewPath` in `adminNavigation.ts`,
like the Pricing tabs.

The agent editor's "Provider settings for this agent" section (`AgentProviderSettings`) lists the settings
the chosen provider lets an agent override (`GET /api/admin/agent-providers/{name}/options`), each rendered with
the typed control of a module parameter (switch, numeric input with range and unit, select, model combo) and the
provider's own value as "Default: ...", with a ceiling setting capped at the value an operator set. A "Reset to default" action removes the agent's value, and only changed
values are stored and sent. Choosing another provider clears the values with a notice; a stored setting the provider
no longer offers is dropped with a notice. The section is hidden for a provider that offers nothing and for CLI
agents. Tests: `tests/ui/features/admin-agents/AgentsTabProviderSettings.test.tsx`.

The `Approvals` entry (Knowledge & AI group, right after Agent Runs, visible to every signed-in user) opens `/approvals`
(`features/approvals/ApprovalsPage.tsx`), the inbox of tool calls that wait for a decision. Pending and History tabs list what
`GET /api/lari/approvals/pending` and `/history` return: tool, agent, who requested it and when, expiry (CLI operations), and for
decisions who decided, the decision and the reason. A waiting call is described in one plain sentence, with the raw arguments behind
"View arguments". Filters (risk, agent, tool, date range, decision) appear only when there are more than five calls. `j` and `k` move
between calls, `a` approves and `d` denies; inline calls that are neither destructive nor privileged and need no statements can be
ticked and approved together with "Approve selected". A member sees the runs they own, an administrator the tenant's. The list refreshes every 10 seconds while the tab is
visible and after every decision. Approve and Deny call the **same run-level endpoints as the chat and the run trace**
(`POST /api/lari/runs/{runId}/approvals/{toolCallId}/approve|reject?reason=`), so a decision has the same effect as in the chat:
the run continues in the background and the reply is stored in its session even when no chat tab is open. Approving a
destructive or privileged call asks for confirmation; Deny needs a reason (3 to 500 characters, sent to the agent as the tool
result and recorded in the audit). Approve is disabled, with an explanation, for a privileged call the user may not approve. After a
decision the page shows "Continuing run…" and polls the run's events until it completes, fails, is cancelled or pauses on another
approval, with links to the run trace and to the chat (the chat opens on the session of the run through the deep link `/chat/{sessionId}`,
where the session holds the reply; the History and Pending rows have the same Open chat action). **CLI agents:** an operation an external CLI agent asked to run is listed (kind "CLI operation", with its summary and expiry) while its run waits in `WaitingForApproval`, and is decided through the same run-level endpoints; as with `POST /api/lari/cli-approvals/{id}/approve` on a waiting run, the decision records the approval, resumes the same run with a new attempt and writes the same audit entry. A CLI request with no waiting run (the legacy path, where the client continues the conversation itself) is not listed; it is decided in the chat. A delegated child that waits for approval is listed under the child's run id, decided on the child, and followed through its root run's events. This path is covered by the runtime pause tests and the existing CLI controller tests, not by a new end-to-end journey. Already-decided, expired, forbidden and removed-run races each show their own message.
**Background actions** share the screen: a tool marked "Run in background" returns an action id to the model at
once, and the action is listed (badge "Background", status, the full id with a copy button, tool, masked arguments, agent and a
link to its run) beside the inline approvals, read from `GET /api/lari/approvals/background?view=pending|history`. Approve, Deny
(a reason is required) and Cancel (shown while `canCancel` is true: pending, or approved and not started) call
`POST /api/lari/approvals/background/{id}/approve|deny|cancel`; none of them resumes a run, so the page does not follow one. The
Details drawer (`GET .../background/{id}`) shows the timeline, decision, attempts and the masked, size-capped result or error,
and refreshes while the action is in flight. The two sources are read once each (newest 100) and merged client-side (the pending list oldest first, so the longest wait is on top; the history newest
first); a source with more items says so instead of cutting silently, and a host without the background endpoint still shows the
inline list. Filters: kind (All, Inline, Background) and, for background, status. 403, 404 and 409 answers show their own
message and refresh the list. The API tool dialog and each MCP tool card have an "Execution" select (Run inline, Run in
background) bound to `executionMode`, sent explicitly on every save. The run trace and the run-event type lists
know the eight `BackgroundAction*` events, which can arrive after the run ended.

A hook's run shows in the run trace as one compact line (`HookStarted`, `HookCompleted`, `HookFailed`): the outcome icon and tag, the hook name, what it ran (`ExecuteTool send_slack`), the event that triggered it, the duration and, for a failure, the short redacted error. A failed hook is a warning, not a failed run. The trace has no expandable body for these rows; the raw event is in the JSON export. The hook editor does not offer the three events as triggers.

A person's decision on a tool approval (`ApprovalDecided`) shows in the run trace as one compact line too: "Approval granted" or "Approval rejected", a tag with the decision, who decided when the event carries a readable name (a raw user id is never printed there) and the reason of a rejection, in the success or denial colour. It is not folded into the tool call card; the `toolCallId` of the event is the link to it.

The route and the entry carry no admin gate; the API decides what each user sees.

The `Agent Runs` navigation entry (Knowledge & AI group, visible to every signed-in user except an administrator who holds `lari.runs.read_all`, who finds the same history, with every user, under Administration, Governance, Runs) opens `/runs`, the run history of the signed-in user
(`GET /api/lari/runs`, newest first, delegated runs included). The screen (`RunHistoryPage`) has:

- **A filter bar.** A search box (placeholder "Search the first words of the message": the text matches the first 200 characters of the user message, 2 to 100 characters, not the answer or the trace), an **Agent** select with type-ahead (a deleted agent is muted and carries "(deleted)", an agent nobody can name shows as "Unknown agent", never a raw id), a **State** multi-select with the run state colours, a **Period** select (Last hour, Last 24 hours, Last 7 days, Last 30 days, Custom range with a date picker; the presets are relative to now) and a **Provider and model** select (the pairs of the runs loaded). The switch **Hide delegated runs** is off by default: delegated runs are listed with a `Delegated` badge and an `Open parent run` link; turning it on sends `includeChildren=false`.
- **The URL holds every filter** (`q`, `agent`, `agentName`, `user`, `state`, `period`, `from`, `to`, `provider`, `model`, `hideDelegated`, `sort`, `session`), so a filtered list can be shared and survives a reload. Each active filter is a named chip button ("Remove filter State: Failed") under the bar, and **Clear filters** resets them all.
- **A sort menu** (Newest first, Oldest first, Longest first) and **Load more**: the list pages by `nextCursor` (keyset, no page numbers), appends the next page and never repeats a run. A cursor the API refuses (`invalid_cursor`) shows a message and Retry reloads the list from the start. The count line reads "50 runs shown", "50 runs shown of 120 matching" or, when the API only estimates, "50 runs shown, about 12,300 matching" (the first page asks `count=estimate`; it is a live region, so a screen reader hears it).
- **The row**: the agent label, the message summary, the state tag, the creation time as relative text with the exact time in a tooltip, the duration, the cost (two decimals, "< US$ 0.01" under a cent, the exact amount in a tooltip, `~` when estimated), a badge with the number of delegated child runs, an `Approval` marker when the run asked for a tool approval, an `Open chat` link (`/chat/:sessionId`) and `View trace`; a click on the row opens the trace, and the run title is a real link that opens in a new tab. In the table the actions are two icon-only buttons (`View trace`, with `Open chat` in the row menu; the name is the tooltip and the accessible name), so the table fits a 1440 px window with the sidebar open, in the user and the administrator view, without a horizontal scroll.
- **Empty states**: "No runs yet", "No run matches these filters" with a **Clear filters** button, and, in the administrator view, "This agent (or user) is no longer in the list" when the filter points to a choice that no longer exists.
- **Phone width**: below 576 px the rows are the record rows of `LariDataTable` and the filter bar moves into a **Filters** drawer (with a count of active filters); the chips stay on the page.

The administrator view is the same screen at `/admin/runs` (Administration / Governance / **Runs**, only for a profile that holds `lari.runs.read_all` itself; see [Administration](administration.md)): it reads `GET /api/admin/runs`, adds the **User** select and an owner column, and fills the Agent and User selects from `GET /api/admin/runs/filters` (with type-ahead for the rest).
Selecting a run
opens `/runs/:runId`. `RunTraceView`, `useRunTrace` and `traceProjection` show
the application timeline projected from Lari.AI agent-run
events. The view groups delegated runs into a nested tree, links to
parent/root/child traces and can export the currently projected trace as JSON. The page names the run by its agent and start time (the run id
sits behind "Run id"), prints the cost once, in the summary strip, and shows "Not reported" for a usage event without tokens. A
completed run opens on a `Final response` card above the timeline: the `output` of the `RunCompleted` event rendered as markdown like a chat answer, with a copy button and, when
the runtime clipped it (4,000 characters), a note with the shown and full length. A run that completed before the event carried the
response shows the text assembled from its own output events, marked as assembled. A step whose event data is `null`, empty, or only
repeats the message shows no `Event data` block; an expanded `Output produced` group shows its assembled text. `useRunTrace` ignores the
history response of a load that a newer load has replaced; `React.StrictMode`
causes exactly that in the Vite development server by running every effect
twice.
This user-facing trace is separate from
OpenTelemetry spans and operator-facing trace backends such as Jaeger; see
[observability](../observability/index.md#application-run-trace-view). Do not
describe the run-event timeline as an OTLP viewer or imply that the UI provides
durable history beyond the retention provided by the backend event store.

## Work plans

The package shows work plans to whoever holds `lari.plans.read`: the menu entry **Plans**, `/plans` and `/plans/:planId`. The
host has to register plans in the API; without that the screens answer "Not found".

- **List**: status, tasks done, spent of the limit, time, and why a plan needs attention. It never approves.
- **Detail**: tasks grouped by state with dependencies and assignee by name, done criteria, attempts with their verdicts and
  run traces, complete outputs (text and media), and the timeline. `lari.plans.manage` shows pause, resume, cancel, add,
  edit, reassign, skip, redo, mark as done, confirm a human criterion and raise limits.
- **Review**: a plan that awaits approval shows its tasks, assignees, tools that write, estimated cost and limits, then
  **Approve and start** or **Reject plan** (`lari.plans.approve`). This is the only place that approves a plan.
- **Limits**: `/admin?tab=plans` (`lari.plans.settings`) edits the defaults and the approval mode.
- **Chat**: a `plan_start` call adds a card with the progress and a link to the plan.

The screens read `api/lari/plans` and `api/lari/settings/plans`. Every change carries the plan version; on a conflict (409) the
plan is read again and the person is told. They follow the `PlanUpdated` event of the runs hub and also read again every ten
seconds while the plan is not finished.

## Module extension contract

The public contract is defined in
[frontendContracts.ts](../../frontend/packages/web/src/app/frontend/frontendContracts.ts).
A `LariFrontendModule` contributes:

- a stable module id, version and label;
- routes (`id`, absolute `path` with `:param` segments, `screen`) and an
  optional `layout`: `workspace` renders the screen full-bleed without sidebar
  and header, `page` renders it inside the shell. When omitted, routes of the
  `core` module are workspaces and all other routes are pages; an optional
  `title` names the screen in the browser tab (see *Browser tab title*);
- an optional `navigationRouteId` on a detail route, naming the route of the
  same module whose navigation entry stays highlighted;
- navigation entries (`group`, optional `section`, `order`, and an `icon` from
  the fixed `FrontendNavigationIcon` set) and optional groups or sections,
  which can carry a landing `path` for breadcrumbs;
- an optional `badge` on a navigation entry: a function of `FrontendContext`
  that returns a count (`LariNavigationBadge`). The sidebar shows the count
  next to the label when it is above zero (`99+` from 99), names the entry with
  it (for example "To approve, 3") and shows nothing for `0`, `null`,
  `undefined`, a non-number or a function that throws. The sidebar calls the
  function on every render, so read a value the host already holds and keep it
  free of side effects; it re-reads the count whenever the sidebar renders
  again (a navigation, or a change of the host context);
- an optional `leafWhenSingle` on a navigation group: when exactly one entry of
  the group is visible to the user, the sidebar shows that entry at the top
  level (a leaf named by the entry's own label) instead of a group with one
  child. With two or more visible entries the group looks as usual, and the
  breadcrumb trail still names the group. When several modules declare the same
  group, one of them setting the flag is enough;
- optional `adminPermissionGroups` for shared administration;
- optional visibility requirements (`requiredPermissions`,
  `requiredBackendModule`, `visibleWhen`) on the module, a route or a
  navigation entry.

Each screen receives `FrontendContext`, decoded route parameters and the
host-owned `navigate` callback. `FrontendContext` carries `tenantId`, optional
`tenantMode` (`SingleTenant` or `MultiTenant`, populated by the shell from the
authentication status; it stays optional in the type for hand-built contexts), `roles`, `permissions`,
`enabledBackendModules` and optional boolean `featureFlags`. Keep product DTOs, API clients, screens and
styles inside the product module. Use only public package entry points; imports
from package internals are not an extension API.

Compose core and product descriptors once:

~~~tsx
const modules = [...coreFrontendModules, ...productModules];

root.render(<LariApplication modules={modules} />);
~~~

**Landing route.** By default the address `/` opens the core chat. A host that
wants another entry (for example a home screen) passes `landingPath` to
`LariApplication`: `<LariApplication modules={modules} landingPath="/home" />`.
The root address is then replaced (not pushed) by that route, "Back to home"
and the not-found button go there ("Back to home" instead of "Back to chat"),
and a new conversation lives at `/chat`, a core route that is always
registered. Every chat screen keeps a link to the landing route in its header
(a conversation's return link takes its place) and an entry in the account menu. The setting applies only when the path is an absolute path of this
origin (one leading slash, not `//`), names a registered route and the route is
visible to the signed-in user; otherwise `/` stays the chat. A host screen that
links home calls `navigate('/')`, which the shell resolves to the landing route.

**Navigation menu options.** The menu closes every group but the active one by default, and its foot button reads "Back to home".
`LariApplication` `navigation` changes this with three optional fields (`LariNavigationOptions`):

- `persistOpenGroups`: a `localStorage` key. The menu then remembers the groups and sections the user opened: going to another
  screen opens the group of that screen and keeps the others as they were, a group the user closed stays closed, and the choice
  survives a reload. Stored values that are not strings or that name a group that no longer exists are ignored, and a storage
  that is full or blocked only means the menu forgets. Use a key of your own (for example `my-host.nav.open`);
- `alwaysOpenGroups`: group ids that are open from the start and cannot be collapsed (a host keeps its brand group in view);
- `homeLabel`: the text of the foot button, of the account-menu entry and of the not-found button (for example "Chat" when
  the landing route is a home screen). The button still calls `navigate('/')`.

Every entry is a real anchor (`<a href="<route path>">`), so it can be opened in a new tab, copied as a link and shows its address on hover; the menu stays the single keyboard stop (the anchor has `tabindex="-1"`). A plain click is cancelled and navigates inside the app once; a click with Ctrl, Cmd, Shift or Alt, or a middle click, is left to the browser and does not also navigate the current tab.

**Chat options.** `LariApplication` `chat` (`LariChatOptions`, exported from `@lari/web/sdk`) changes the chat of the shell:
`getRunHeaders: () => Record<string, string> | undefined | Promise<...>` adds headers to the request that starts a run
(`POST /api/lari/runs`), read each time a run starts, so a host can send its active brand and channel (`X-Lari-Brand-Id`,
`X-Lari-Channel-Id`) without wrapping `fetch`. The package's own `Authorization` and `Content-Type` always win over a header of
the same name, and a function that throws only means no extra header (the run still starts). The same option exists on `useLari`
(`useLari(token, baseUrl, { getRunHeaders })`). Nothing changes without it.
`getReturnLink(origin)` names the label and path of the link back shown when the chat address carries `?from=<origin>`; without
it, `?from=approvals` links back to the Approvals screen when the user has it. `onCancelMediaJob(jobId, sessionId)` adds a Cancel
button to the progress card of a running media job (see [the session channel](#results-published-into-the-conversation-usesessionchannel)).

`suggestions` replaces the starting points of a new conversation and `isAutomaticTest(session)` keeps test conversations behind "Show automatic tests". `registerToolNames` gives the words used for tools.

`nameApprovalArgument: ({ toolName, key, value }) => string | undefined` names a value on the chat's approval card, so an id reads as
the thing it stands for (`brandId` as the brand's name). It is asked for each scalar value and each item of a list; return nothing for
a value the host does not know. The named text appears in the card's rows and in its sentence, and the raw arguments stay under
*Technical details*. It runs while the card renders, so read from data the host already holds, and pass a new function when that data
changes. A function that throws only means the value is shown as it is. The approvals screen is not affected: it shows the argument
summary the server wrote.

The mobile drawer (the header menu button below 992 px) always shows the whole tree with every group open, whatever the route
and the stored state, so a phone user does not have to hunt for a folded group.

**Browser tab title.** The shell sets `document.title` to "<Screen> · <Base>" on every route and puts the previous title back
when it unmounts. The screen name is the route `title`, else the label of its navigation entry (a detail route has its
parent's), else nothing (only the base). The core routes are named (Chat, Preferences, Run trace; Agent Runs and Approvals come
from their entries), the not-found page reads "Page not found" and the sign-in page "Sign in". The base is
`documentTitleBase` (default "Lari"). A host adds a part between the two with `useDocumentTitleSegment(text)` from
`@lari/web/sdk`: a component that knows the active brand calls `useDocumentTitleSegment(brand.name)` and the tab reads
"Reports · Northwind · Lari" while that component is mounted. An empty value adds nothing and several segments keep the order
they appeared in. A screen that knows a better name than its route calls `useDocumentTitleScreen(record.name)`: it takes
the place of "<Screen>" while the component is mounted, and the route name returns after it.

**Go to search.** On every page screen (not on workspace routes such as the chat), Ctrl+K (Cmd+K on a Mac) opens a search over the
pages of the menu and the person's recent runs, plus agents and users for an administrator. Arrow keys move, Enter opens, Escape
closes.

**Pages the role cannot open.** An address that exists but whose route is hidden by the person's role shows "Not available for your
role" and says to ask an administrator, instead of "Page not found".

**Scroll position.** A page opens at its top: when the route changes the shell scrolls the window to the top (not for a workspace
route such as the chat, whose address changes while the conversation stays in view). When the new address carries a `#`
anchor that names an element already on the page, the shell scrolls to that element instead.

**Tab bars on a phone.** `LariTabs` keeps the strip (scrollable, with a fading edge where more tabs wait). When the tabs do not
fit and the window is 575 px or narrower, an "All sections" menu is added to the bar (antd's own "more" menu is not drawn for a
phone user agent): it lists every tab and switches to the one chosen. On a desktop browser the bar's own overflow button is
named "More tabs". A bar that scrolls without antd's own menu also shows a keyboard-focusable chevron ("Show more tabs", "Show earlier tabs") on each side that has tabs out of view; it moves the focus to the nearest cut-off tab, which scrolls into view.

`FrontendModuleRegistry` checks module, route and navigation identifiers,
paths, group/section consistency and contributed permissions. The application
requires unique module ids, route ids and route paths. If registration reports
errors, `LariApplication` stops before mounting authentication and shows the
module id and validation reason in an accessible alert. The host's composition
test must still require zero registry errors, so a bad catalog fails before it
reaches an application session.

### Actions under chat messages (`chatMessageActions`)

A module adds controls under the finished messages of the chat (a rating, a bookmark, a "create task from this") by declaring
`chatMessageActions` on its `LariFrontendModule`. The chat owns the place and the order; the action owns what it draws and calls, so
no change in the chat is needed.

```tsx
const rateAction: LariChatMessageAction = {
  id: 'ratings-rate',          // unique across the composed host
  order: 10,                   // lower first
  roles: ['assistant'],        // default: assistant messages only
  visibleWhen: ({ message }) => message.content.length > 0,
  render: (context) => <RateButtons message={context.message} sessionId={context.sessionId} />,
};
```

The context carries the message (`id`, `role`, `content`, `createdAt`, `runId`, `agentName`, and `toolCalls` with each tool's name, status and result), the open conversation id (`null` before the
first message of a new one) and the `FrontendContext` of the signed-in person. Actions of a module appear only while the module is
active for the tenant, as for routes, and a message still being answered shows none. Use the classes `message__action` and
`message__action--active` for a button that looks like the others. The registry refuses an action with no id or `render`, or an id another
module already registered; `registry.getChatMessageActions(context)` returns the actions in display order.

### Spending limits of a module (`spendNotices`)

A module that enforces a spending limit of its own (images, voice and video, say) declares `spendNotices` on its `LariFrontendModule`:
each has a unique `id` and `render(context)`. The notice is drawn next to the agent-run limit on Spending limits and on the system
status overview while the module is active for the person. Return a component that loads its figures and draws nothing when there is
no limit.

### Watchers of a module (`backgroundWatchers`)

A module that has something to tell on every screen (a long job finished, say) declares `backgroundWatchers` on its
`LariFrontendModule`: each has a unique `id` and `render(context, navigate)`. The application layout mounts it while the module is
active for the person, so return a component that keeps its own state outside itself and usually draws nothing.

## Shared UI, styling and failure behavior

The community package owns shared design-system components, hooks, layouts, tokens,
the base stylesheet and the generic shell styles. A host loads the base reset
and package stylesheet once, then adds product styles after them. Product CSS
must be scoped to the owning module; do not copy global fonts, reset, shell
rules or core component styles.

The root error boundary provides a recoverable fallback for uncaught render
errors. A module boundary isolates screen failures. Shared components provide
loading, empty and error states, confirmation dialogs, keyboard/focus handling
and responsive chat/admin layouts. Reduced-motion rules apply where the
component animates. Recoverable API failures and `429` responses should expose
the retry or wait state instead of repeating an action implicitly.

### Design consistency

One rule per concern, applied by a shared component or token so a screen does not restate it. To pick a component, start with [which component for what](components-guide.md).

- **Brand and themes.** The primary colour is the same violet in both themes. In the dark theme the primary is `#6957ef` (white text on it is 5:1), its text and link tone is `#b9b0ff` (above 9:1 on the dark page surface) and its soft fill `#221e4f`; the full ramp is in `tokens.ts` and its contrast is checked in `tokenContrast.test.ts`. The chat uses the admin look in the light theme: a light sidebar (`colorBgContainer` with a `colorBorderSecondary` edge), a soft-tinted user bubble (`colorPrimaryBg`) and a round avatar.
- **Sign-in and first access** are one centred form with the wordmark, a level-1 heading and no marketing panel. First access ends in **Create administrator account** and says the password needs at least 10 characters; it also asks for the setup code when the installation has one. **Preferences** holds two-step verification (QR code drawn in the browser, key to type, recovery codes shown once) and **Sign out of all devices**. An account that must have a second factor and has none sees only that setup screen.
- **Chat home** has no caps eyebrow; each of the three suggestion cards has its own icon.
- **Page titles.** Every screen has one h1 and it equals its sidebar entry (`ADMIN_TAB_TITLES` in `adminFrontendRouteManifest.ts` is the one table; `adminTitlesAlign.test.ts` fails when a title and its entry drift apart). Sub-views of a tab keep their own name.
- **Row actions** (`LariRowActions`): one primary action stays inline; a destructive action (Delete, Revert, Cancel) is never inline, it is the last item of the "More actions" menu after a divider. The one exception is a decision that is two equal choices: Approve and Deny stay inline with their labels (`showLabel`, `keepInline`). The primary action of an item that waits for a decision (`needsDecision: true` with `primary: true`) is a filled button, named "<Action> <item title>"; every other action, and every action of an informational row, stays a link or ghost button. A host overrides this per action with `variant: 'filled' | 'link'`.
- **Lists** (`LariDataTable`) page by 25 rows and never scroll sideways: by the width of their own container they are a record row, a priority table (columns leave by priority into a row detail; right-aligned tabular figures for `money` and `number`) or a master-detail with a panel or drawer. A reporting list whose columns are compared row by row (usage and cost) passes `layout="table"` (the old `narrowLayout="scroll"` means the same). See [adaptive lists](adaptive-lists.md). A list with two or more sortable columns passes `sortSelect="multiple"` to get one toolbar "Sort by" select (with a direction button) beside the sortable column headers; the default `auto` shows the select only where the headers cannot sort. The usage analytics tables (`UsageEntityTable`) and charts (`UsageCostChart`, `UsageRankedBars`) are drawn with SVG and the theme tokens, in a fixed-height box.
- **Status** is always a `LariStatusTag` in one of five tones (success, info, warning, error, neutral); feature code never passes a colour to an antd tag. The content and review screens of a host share one vocabulary: `StatusTag`, with `STATUS_TONES`, `STATUS_LABELS` and `isKnownStatus` (exported from `@lari/web/ui`), gives a value the same tone and wording on every screen (`labels` overrides the words of one screen, never the tone), and a test fails on an enum value the registry does not know. Two values never share a colour by accident: `Stale` (transient, clears by itself) is a warning and `Expired` (a credential that needs action) is an error. A link built from imported or searched data goes through `safeLinkHref` (`@lari/web/ui`), which accepts only absolute `http`, `https`, `mailto` and `tel` URLs and returns null for anything else. Enumerations such as tool risk and permissions go through `toolRiskLabel` and `permissionLabel`, so a screen never prints `Write` or `lari.tools.execute`.
- **Counts name one thing in the singular.** A list counter takes `itemNoun` and `itemNounSingular` (`LariDataTable`); any other "N things" text uses `pluralWord(count, 'tool')` or `pluralWord(count, 'entity', 'entities')` (`utils/formatting`), so a screen never prints "1 tools", "1 events" or "skill file(s)". Zero takes the plural.
- **Notes** use `LariAlert` (tone `note` with a heading for a standing explanation); an empty state keeps its text to about 72 characters per line; a code block shows 12 lines and a "Show all" toggle.
- **Machine text** (a configuration key, an id) stays out of the sentence that tells the person what to do: `LariTechnicalDetails` holds it in a closed "Technical details" disclosure. A value the host owns (a pinned module parameter) is shown as read-only text, not as a disabled input, and a secret is shown as "Set (hidden)" (a saved secret the person may change reads "Saved (hidden)", with Replace and Remove).
- **Setting rows** (`LariSettingToggle`) put the switch first, then the label and its explanation.
- **Icons** come from one registry (`lariIcons` in `design-system/icons/lariIcons.tsx`): one glyph per concept (the hierarchy glyph is the agent tree only, a key is a secret, the dashboard glyph is Status, the bar chart is Analytics, the terminal glyph is code). A test fails when two concepts share a glyph.
- **Identifiers.** A raw id is a `LariCopyChip` (monospace, never broken mid-token, with a copy button) or a tooltip; the friendly name carries the screen. A drawer closes with one X at the right; its footer puts the destructive choice on the left and the primary action on the right.
- **Forms.** An on/off setting is a switch inside the dialog body (never the footer); a long dialog is a flat list of `LariFormSection`s with optional settings under an "Advanced settings (N)" disclosure; a form ends with a `LariFormFooter` right under its fields (sticky when it scrolls) that names why Save is disabled (`blockedReason`). A decimal field is a `LariDecimalInput`: it shows and accepts the tenant locale separator and always hands the canonical "." value to the code.
- **Tables.** The pinned Actions column is opaque, a sorted header keeps the header fill, a row of a list opens its record, cost and count columns are right-aligned, and a list that fits one page shows no pager.
- **Page rhythm.** The admin shell keeps 16 px between header and tabs (`admin-page-shell`); under 576 px icon buttons, row actions and navigation entries are 44 px high.
- **Touch targets and overflow on a phone.** At 576 px and below every primary button (`.ant-btn-primary`, the legacy `.button--primary`, the dialog footer buttons and the chat Send button) is at least `--lari-touch-target` (44 px) on both axes, from one shared block of `App.css` that is not scoped to a screen, so dialogs and drawers are covered. The page shell and the admin page can shrink below their content, and the modules table scrolls inside its card, so no screen widens the page at 390 px. For a coarse pointer or a window up to 768 px the data-table controls, copy chips, pagination, number-input steppers and tab strips reach 44 px as well (see [adaptive lists](adaptive-lists.md)).
- **Dialog focus.** `LariModal`, `LariDrawer` and `useLariConfirm` wrap Tab inside the dialog (Tab on the last control goes to the first, Shift+Tab on the first goes to the last, from `design-system/hooks/useDialogFocus.ts`) and give the focus back to the control that opened the dialog when it closes by Escape, the close icon or the footer, even though the page unmounts the dialog.
- **Chat conversations.** Each row of the conversation list has a "More actions" menu (the open conversation carries `aria-current`); its Rename item opens a one-field dialog (`RenameConversationDialog`: required, at most 120 characters, the API's refusal is shown inside the dialog, Save is disabled with a reason until the name changed) and calls `PATCH /api/lari/sessions/{id}`. The address is the source of truth for the open conversation: `/chat/<id>` loads that conversation on a direct open, a reload and Back or Forward, `/` is a new conversation, and an id that does not exist or belongs to another account shows "Conversation not found" with a New conversation action, not an error to retry. A conversation started by the first message puts its id in the address without reloading it; deleting the open conversation replaces the address with `/`. A run that is cancelled shows a neutral "Cancelled" badge, never "Failed".

### Loading experience

One loading indicator serves the whole application: the animated Lari mark. The mark is the Lari symbol (rounded square, the "L" stroke and the spark), drawn by one CSS-only animation of about 2.6 seconds that loops: a soft glow behind the tile pulses, a thin gradient arc travels around it, the "L" draws itself with its stroke, the spark pops in with a small overshoot, and the "L" and spark fade before the next round. Only `transform`, `opacity` and `stroke-dashoffset` animate, so it stays cheap. With `prefers-reduced-motion` the finished mark is static and only breathes in opacity.

- **Splash.** `frontend/apps/oss-web/index.html` paints a centred splash with inline CSS and one small inline script, so it appears with the first bytes and needs no font or request. It reads the `lari.theme-mode` key that `LariThemeProvider` writes (and falls back to `prefers-color-scheme`), announces "Loading Lari.AI" as a polite status, and is removed when the app calls `window.__lariSplashDone()` (`dismissSplash` and `useSplashDismissal` in `src/app/splash.ts`; the app does so once authentication is resolved, or when a startup error screen replaces it). The splash stays at least 250 ms and then fades out in 300 ms. After 15 seconds it shows a Reload button; a script or module preload that fails to load shows an error with Reload instead of the animation. A host without this splash is unaffected: the call is a no-op. The reference host loads `config.js` with `defer` and its bundle stylesheet without blocking (a small build plugin in `vite.config.ts`), so the first paint is the splash and not a wait for 90 kB of CSS: measured with a Slow 3G profile the first contentful paint moved from about 3.8 s to 0.6 s.
- **`LariLoader`** (`src/design-system/components/LariLoader.tsx`, exported from the design system). Variants: `screen` (fills the viewport, used for the bootstrap when no splash covers it), `page` (centred in the content area of a page or tab, `min-height` 320 px) and `inline` (the small mark next to text, for refresh actions, chat lists and captions). Props: `label` (visible text, also the accessible name), `hiddenLabel` (screen-reader only, default "Loading"), `delayMs` (default 150, so a fast load never flashes a loader; `0` shows it at once). It is a `role="status"` with `aria-busy` and `aria-live="polite"`, follows the antd theme variables (dark mode needs no extra rules) and adds the class `lari-loader--reduced-motion` for `prefers-reduced-motion`.
- **Helpers.** `LariLoaderGate` (`loading`, children: the loader or the content), `useDelayedVisible(active, delayMs)` and `LariSkeleton` (placeholder bars for a table or card body).
- **Rules.** Use `LariLoader` for page, tab, screen and lazy-route loading, and `LariPageSkeleton` where the shape of the page is known (the admin lists and the run history); keep the antd button `loading` prop or the icon spinner for a button that is saving. The loader is never positioned from the corner of its parent: only `screen` is fixed, with `inset: 0`, and a guard test (`tests/ui/design-system/theme/loaderLayout.test.ts`) keeps it so. Tables that use the antd `loading` prop keep antd's own overlay.

- **Heavy libraries load on first use.** The SignalR client (`@microsoft/signalr`), the markdown parser (`marked`) and its sanitiser (`dompurify`) are not part of the entry chunk. `services/realtime/signalr.ts` (`loadSignalR`) loads the client when the chat or a run trace first opens a live connection; `utils/markdownLoader.ts` loads the parser and sanitiser (`utils/markdown.ts`) when the first message is rendered. Both share one promise and forget a failed load, so the next attempt retries. `MarkdownContent` shows the text as plain text, line breaks kept, until the parser has arrived (a single short request on the first message of a visit), then switches to the formatted message. A host that builds on `@lari/web` and imports these libraries itself keeps them in its own chunks; the package no longer forces them into the entry.

Screenshots: [Loading experience](screenshots.md#4-splash-on-first-load-light).

## Host runtime configuration

The shared shell reads the API base URL once, when the module loads, in this order:

1. `window.__LARI_CONFIG__.apiUrl`, normally set by a `config.js` script that the host page loads before the bundle;
2. `process.env.REACT_APP_API_URL`, if the host build substitutes it (the community Vite build does not);
3. the package fallback `https://localhost:7288`.

A host should therefore always ship `config.js`. The community host does: `frontend/apps/oss-web/public/config.js`
sets `http://localhost:8080`, which matches the community API Compose port. In the container, Nginx regenerates that file at
startup from `LARI_API_URL`; `LARI_RUNTIME_CONFIG_MODE=configMap` leaves a mounted `config.js` untouched (used by the
`l4ri-app` Helm chart). Authenticated REST calls and the SignalR run hub both use this base URL. Variable rules,
ports, the container image and Compose settings are in [Hosting and runtime configuration](hosting.md).

## Build and validation commands

All commands run from `frontend/` and need Node.js 20 or later. The first seven are steps of the `build-and-test` job in [ci.yml](../../.github/workflows/ci.yml); the CI job also runs `npm run update:manifest -- --check` in `packages/web`, `node scripts/check-mojibake.mjs` and `npm pack --dry-run` from the repository root.

| Goal | Command |
| --- | --- |
| Install the shared package | `npm ci --prefix packages/web` |
| Check the package boundary | `npm run check:boundary --prefix packages/web` |
| Build, then run node and Vitest tests | `npm test --prefix packages/web` (`pretest` runs the build, then `test:node` and `test:ui`) |
| Inspect the tarball | `npm run pack:dry-run --prefix packages/web` |
| Install the tarball in a clean consumer | `npm run verify:consumer --prefix packages/web` |
| Check the community host boundary | `npm run check:boundary --prefix apps/oss-web` |
| Build the community host | `npm ci --prefix apps/oss-web` then `npm run build --prefix apps/oss-web` |
| Refresh the source manifest after editing package sources | `npm run update:manifest --prefix packages/web` |
| Reject JSX `style` attributes in all three source roots | `npm run check:no-inline-styles --prefix packages/web` |
| Run the community host in development | `npm run dev --prefix apps/oss-web` (all interfaces, port 3000) |
| Serve the built community host | `npm run preview --prefix apps/oss-web` (all interfaces, port 3000) |
| Run the design system gallery | `npm run dev --prefix apps/gallery` (`http://127.0.0.1:3103`); see the [gallery README](../../frontend/apps/gallery/README.md) |

The CI `design-system-gallery` job installs, checks the boundary, builds and captures the gallery.

## Security rules

- Protected REST and SignalR calls use the Lari.AI access token.
- Do not render, log or copy tokens into module state; provider credentials stay
  server-side and external login uses a one-time exchange code.
- Frontend role, permission and module gates control visibility only. The API
  and runtime must enforce the same access rules.
- Tenant and user ids supplied by navigation, forms or URL state do not grant
  access; the server derives and checks authorization.
- Secrets are write-only after creation and remain masked by the API.

## Adoption checklist

A host that composes the package should verify that:

- the host manifest and lockfile pin an exact published package version (never a sibling checkout path or pre-populated `node_modules`);
- application, SDK, auth, UI and CSS imports resolve only through public entry points;
- every core descriptor and every product descriptor appears once, with zero registry errors;
- core and product screens share the same auth and tenant context;
- global styles load once and product selectors stay with their owners;
- a clean checkout builds and passes the frontend gates, including deep-link refreshes and representative product routes.

The package gates exercise the package contract. They do not include authenticated browser journeys against a live backend or a cross-browser visual baseline.

## Source map

- [LariApplication.tsx](../../frontend/packages/web/src/app/LariApplication.tsx)
- [Core frontend catalog](../../frontend/packages/web/src/app/frontend/coreFrontendModules.ts)
- [Administration module](../../frontend/packages/web/src/app/frontend/adminFrontendModule.tsx)
- [Admin route manifest](../../frontend/packages/web/src/app/frontend/adminFrontendRouteManifest.ts)
- [Module registry](../../frontend/packages/web/src/app/frontend/frontendModuleRegistry.ts)
- [Run history screen](../../frontend/packages/web/src/features/trace/RunHistoryPage.tsx)
- [Run trace screen](../../frontend/packages/web/src/features/trace/RunTraceView.tsx)
- [Run trace projection](../../frontend/packages/web/src/features/trace/traceProjection.ts)
- [Run trace hook](../../frontend/packages/web/src/hooks/useRunTrace.ts)
- [Module contracts](../../frontend/packages/web/src/app/frontend/frontendContracts.ts)
- [Authentication provider](../../frontend/packages/web/src/app/AuthContext.tsx)
- [Chat page](../../frontend/packages/web/src/pages/ChatPage/LariChat.tsx)
- [community reference application entry](../../frontend/apps/oss-web/src/main.tsx)
- [Package README](../../frontend/packages/web/README.md)
- [Administration screens](administration.md) and [hosting and runtime configuration](hosting.md)

## Typed adjustments, first load and touch targets

While exactly one action waits for approval in a conversation and no question is open, a typed message (up to 500 characters) declines it with that text
as the reason, so the change can be asked for without leaving the chat. Typed text never approves; approval stays on the card.

Translations are downloaded only for the user's language and each screen and administration tab is its own file. A host that renders package components
without `LariApplication` calls `ensureLanguage(language)` before drawing a translated screen. Every button is a 44 px target on a touch screen or a
narrow window and keeps its usual size with a mouse.

## Shared read, polling and the spending warning

`useResource` reads data so that an old answer never replaces a newer one, and `usePolling` repeats a read and stops while the tab is hidden. Before a
message is sent, the chat warns when a spending limit is at 80% or more (or past its alert threshold) or was reached; amounts of a limit shared with
others are not shown without `lari.usage.read`. The warning is not yet proven in a running installation.
