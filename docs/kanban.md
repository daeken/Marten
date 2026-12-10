# Kanban-driven development

Status: phases 1, 2a, 2b, 2c and 2d shipped; phase 3 begins with the project overview. Implementation
contract for the board, its API, its agent tools and the web UI. SPEC.md carries the durable rules;
this file carries the wire shapes and file layout the workstreams code against.

## What a board is

One board per project, stored beside the project in `~/.marten/projects/<projectId>/board/`.
Columns are freeform and ordered. Cards are human-level intentions; they are not work orders and
they do not own agents. A card may be associated with many agent tasks and a task may serve many
cards. Nothing about a column's name changes execution behaviour: moving a card never starts,
stops or cancels an agent.

Execution state shown in the UI is *derived* from Marten's existing agent and task state. The board
never stores a second, independently mutable copy of "is an agent running".

## Files

```
board/board.json          columns, cards, schema version, monotonic version
board/history.jsonl       append-only activity log, one JSON object per line
```

`board.json` is written only through `BoardStore` with an atomic replace. `history.jsonl` is
append-only and never rewritten; readers tolerate a truncated final line.

### board.json

```jsonc
{
  "version": 12,                       // monotonic, bumped by every accepted mutation
  "columns": [                         // ordered: array order is display order
    { "id": "col-backlog", "title": "Backlog", "role": "backlog" },   // role optional, free text
    { "id": "col-pending", "title": "Pending", "role": "pending" }
  ],
  "cards": [                           // unordered in the file; order is (columnId, position)
    {
      "id": "c-1a2b3c4d",
      "columnId": "col-backlog",
      "position": 1024,
      "title": "Add XFS support",
      "description": "markdown",
      "spec": "markdown",
      "acceptance": [ { "id": "ac-1", "text": "mkfs.xfs image mounts", "state": "pending" } ],
      "priority": 2,                    // lower is more important; null when unset
      "labels": ["kernel", "fs"],
      "links": [ { "kind": "url", "target": "https://…", "title": "design note" } ],
      "dependencies": [ { "cardId": "c-9f8e7d6c", "kind": "blocks" } ],
      "parentId": null,
      "progress": "AArch64 boots; userspace ELF loading outstanding.",
      "evidence": [ { "id": "ev-1", "kind": "commit", "target": "abc1234", "summary": "…", "at": "…", "by": "agent id" } ],
      "decisions": [ { "id": "d-1", "question": "…", "context": "…", "options": [ {"label":"…","description":"…"} ],
                        "recommendation": "…", "blocking": true, "state": "open", "answer": null, "at": "…" } ],
      "work": [ { "agentId": "…", "task": "…", "note": "…", "at": "…" } ],
      "budget": { "maxUsd": 12.5 },     // optional, advisory
      "archived": false,
      "createdAt": "…", "createdBy": "…", "updatedAt": "…", "updatedBy": "…"
    }
  ]
}
```

Rules:

- `id` values are server-generated and stable: `c-` plus eight hex characters for cards, `col-` plus
a short slug for default columns and `col-` plus eight hex characters for new ones. Ids are never
reused.
- `position` is a sparse integer (steps of 1024) so a single move rewrites one card. The store
renumbers when a column's positions collide or exceed the sparse window.
- Unknown JSON properties on read are ignored; `null` clears an optional field on patch.
- A new board materialises the five default columns (Backlog, Pending, In Progress, Blocked,
Completed). Deleting a column requires a target column when it still holds cards; it never deletes
cards.
- Archive, never delete: archived cards stay in `board.json` with `archived: true` and are excluded
from the default board read.

### history.jsonl

```jsonc
{ "at": "2026-12-06T…Z", "actor": "Orchestrator (orch-…) or Sera", "action": "card.create|card.update|card.move|card.archive|card.restore|column.create|column.update|column.move|column.delete|decision.ask|decision.answer|evidence.add|work.attach", "cardId": "c-…", "summary": "human sentence", "reason": "optional", "version": 13 }
```

## Concurrency

- Every mutation runs under one per-project lock inside `BoardStore`; the version bumps once per
accepted mutation.
- `PATCH`/`move` accept an optional `expectedVersion`. When present and stale, the request fails
with `409` and `{"error":"board-version","version":<current>}`. A card PATCH also accepts
`expectedUpdatedAt` (the card's `updatedAt` the client last read), so an agent cannot silently
overwrite a human edit it never saw; it is refused the same way.
- Read-modify-write is always: read the card or board, patch with the version you read.

## HTTP API

All routes are under `/api/projects/{projectId}/board`, operator/paired authority only
(`.AllowPaired()`), `Cache-Control: no-store`. A missing project is `404`, a malformed body `400`,
a stale expected version `409`, an unknown column or card reference `422`.

| Method | Path | Body | Result |
| --- | --- | --- | --- |
| GET | `` | `?includeArchived=true&column=&label=` | `{version, columns, cards}` (summaries) |
| GET | `/cards/{cardId}` | | full card + `history` (last 50 entries for that card) |
| POST | `/cards` | `{title, columnId?, description?, spec?, acceptance?, priority?, labels?, links?, parentId?}` | `201` full card |
| PATCH | `/cards/{cardId}` | any mutable card field + optional `expectedVersion`/`expectedUpdatedAt`; `columnId` moves the card in the same mutation | full card |
| POST | `/cards/{cardId}/move` | `{columnId, position?, before?, after?}` | full card |
| POST | `/cards/{cardId}/archive` | `{archived: true}` | full card |
| POST | `/cards/{cardId}/evidence` | `{kind, target, summary?}` | full card |
| POST | `/cards/{cardId}/work` | `{agentId, task?, note?}` | full card |
| POST | `/cards/{cardId}/decisions` | `{question, context?, options, recommendation?, blocking?}` | full card |
| POST | `/cards/{cardId}/decisions/{decisionId}/answer` | `{choice?, text?}` — `choice` is the 0-based option index | full card |
| GET | `/history` | `?card=&limit=&before=` | `{entries, hasOlder}` |
| POST | `/columns` | `{title, role?, position?}`; `?includeArchived=` | full board |
| PATCH | `/columns/{columnId}` | `{title?, role?, position?, expectedVersion?}`; `?includeArchived=` | full board |
| POST | `/columns/{columnId}/move` | `{position, expectedVersion?}`; `?includeArchived=` | full board |
| DELETE | `/columns/{columnId}` | `{targetColumnId?, expectedVersion?}`; `?includeArchived=` | full board |

Acceptance criteria are `{id, text, state}`: `state` is stored trimmed, and `met` is recognised regardless of case, so `" Met "` becomes `met`. A criterion keeps its id while its trimmed, case-insensitive text is unchanged, and only a criterion named explicitly as met or pending changes state.

A card summary is the card without `description`, `spec`, `evidence`, `decisions`, `work` and
`links`: `{id, columnId, position, title, priority, labels, acceptance: {total, met}, archived,
updatedAt, progress, blockingDecisions, dependencies: string[], parentId}`. The UI fetches one card
for detail; agents read focused subsets through tools rather than loading the whole board.

Every accepted mutation broadcasts one event through the existing hub:
`{type:"board", projectId, version}`. The UI refreshes the open board on that event; no transcript
traffic is created.

## Agent tools

New tools live in `src/Marten/Tools/BoardTools.cs` and are available to every agent, scoped by the
agent's own project (`ProjectId == null` means no board access). They never widen authority: board
access does not grant spawning, messaging, spending or repository rights.

| Tool | Arguments | Notes |
| --- | --- | --- |
| `board_read` | `project?`, `column?`, `label?`, `cardId?`, `includeArchived?`, `limit?` | Card summaries plus column list; one full card when `cardId` is given. Default limit 50, max 200. |
| `card_create` | `project?`, `title`, `column?`, `description?`, `acceptance?` | Returns the new card. |
| `card_update` | `project?`, `cardId`, any of `title`, `description`, `spec`, `acceptance`, `priority`, `labels`, `progress`, `column?` | Requires `expectedVersion`-free semantics: the tool reads current state first and sends the version it read. |
| `card_move` | `project?`, `cardId`, `column`, `position?` | |
| `card_archive` | `project?`, `cardId`, `archived?` | |
| `card_evidence` | `project?`, `cardId`, `kind`, `target`, `summary?` | |
| `card_decide` | `project?`, `cardId`, `question`, `options`, `recommendation?`, `blocking?` | Opens a decision. |

`project` defaults to the caller's project and crossing into another project is refused, not
silently allowed. Tools return compact text plus the card id; the model never gets the whole board
unless it asks for it.

Orchestrator prompt: a board exists per project; treat it as the project's authoritative statement
of intent and priorities. Keep routine implementation in tasks and only put human-level outcomes
on the board.

## Web UI

First-class project view beside conversations:

- **Board**: horizontally scrolling columns, inline column and card creation, drag-and-drop
  movement between and within columns (optimistic, reconciled by version), compact cards showing
  priority, labels, acceptance progress, blocking decisions and dependency markers. Search box and
  a per-column "add card" affordance. Archived cards hidden by default behind a toggle.
- **Card detail**: a side panel (desktop) or full screen (phone) with specification, acceptance
  criteria, progress, evidence, decisions, associated work and card history. Markdown rendering
  reuses `react-markdown`. Editing title, description, spec, progress, labels and acceptance
  criteria writes back to the API; a conflict surfaces the server's newer version instead of
  overwriting it.
- Empty board is a valid state and must look intentional: the five default columns and an
  invitation to add the first card.

Phase 1 ships no conversation UI: card conversations, the decision inbox and the cross-project
overview are phase 2 and build on the same card records.

## Phase 3a: the cross-project overview

One page answers "where does everything stand, and what is waiting on me" without opening projects.

- `GET /api/overview` (operator or paired only, `no-store`, read-only) returns, for every project that
  has a board: `{projectId, name, labels, version, updatedAt, columns: [{id, title, position, cardCount,
  archivedCount}], cards: {total, open, archived}, acceptance: {met, total}, blockingDecisions,
  lastActivity}` and, at the top level, `{projects, blockingDecisions, agentsWorking}`. A project with
  no board is reported with `hasBoard: false` and no counts, and one whose board cannot be read is
  reported as unavailable rather than failing the page.
- Bounded work: the overview reads board summaries only, never full cards, and never writes a board,
  bumps a version or creates a board file. A limit on projects keeps the response small; the shape
  carries counts so the page needs no per-project follow-up.
- The page shows each project as a card: its columns as compact counts, acceptance progress, how many
  decisions are blocking, and how recently anything moved. Clicking through opens that project's
  board. A project with nothing waiting must still say what it is doing rather than looking empty.
- The overview grants nothing: every action it offers is a plain navigation into an existing board or
  the decision inbox.

## Phase 2d: execution state on the card, and control that asks

A card shows the work serving it as it actually is, and any control it offers is an explicit
instruction to the orchestrator rather than a hidden switch on the runtime.

- Served cards gain a read-only `agentStatus` on every work item that names an agent (kind `agent`, or
  any item carrying an `agentId`): `{status, detail, task}` where `status` is the agent's live status,
  `detail` its status line if it has one, and `task` the title of the task it is on now, if any. It is
  resolved when the card is served, never stored, and an unknown or deleted agent simply has none.
- Derived means derived: column, position and any stored card field are untouched by an agent's
  state, and reading a card never writes one. A card in a progress column with no agents is normal.
- Control is a message, not a mutation. Start, pause and resume post one card message with fixed,
  visible text ("Start work on this card", "Pause the work on this card", "Resume the work on this
  card") through the existing conversation route, attributed to whoever pressed it, and the project's
  orchestrator decides what that means for its agents and tasks. Nothing about execution is stored on
  the card, so the record of who asked for what stays in the thread and in history.
- Never duplicate: the orchestrator checks existing agents and tasks for the card before spawning or
  nudging anything, and reports back on the card what it did or why it did nothing.

## Phase 2c: the decision inbox

An open decision is a question a person must answer, and it should find that person rather than wait
inside a card nobody opened.

- `GET /api/decisions` (operator or paired only) lists open decisions across every project, each as
  `{projectId, projectName, projectLabels, cardId, cardTitle, columnId, decisionId, question, context,
  options: [{label, description}], recommendation, blocking, at}`. Blocking decisions come first, then
  the oldest. `?projectId=` narrows to one project and `?limit=` caps the list, newest-first selection
  bounded to 200.
- Answering is the existing card route,
  `POST /api/projects/{projectId}/board/cards/{cardId}/decisions/{decisionId}/answer`, with `choice`
  (0-based option index) and optional `text`. The answer is recorded on the card as before, and the
  card's board version moves once.
- One `{type:"decision-answered", projectId, cardId, decisionId}` event per answered decision, and the
  project's orchestrator is woken with one queued message naming the card, the question and the chosen
  label, so it can act without polling. Delivery is best effort and never fails the answer.
- Answered decisions leave the inbox because they are no longer open; the card keeps the answer and
  the history row. Nothing is ever deleted by the inbox.
- The inbox grants nothing: its answers are ordinary card mutations, so authority is exactly that of
  the card, and an inbox read never writes.

## Phase 2b: work association and mechanical evidence

A card records the work that serves it, and the work reports back on its own.

- `card_work` (agent tool, and `POST …/cards/{cardId}/work` already exists over HTTP) attaches or
  detaches one item: `{kind, target, title?, detach?}`. `kind` is one of `task`, `session`, `agent`,
  `commit`, `pr`, `url`. `target` is the task number, agent id, commit sha, PR number or URL. One
  card may carry many items; the same kind and target twice is a no-op, and detaching removes the
  matching item only. Unknown kinds and self-referential targets are refused.
- When a task that carries a completion check is marked done, Marten appends evidence to every card
  whose work items name that task, in that project only: `kind: "test"`, `target` is the check
  command, `summary` names the agent and task and says it passed. Identical evidence already on the
  card is not repeated, and a card may receive at most one such append per task completion.
- Mechanical evidence never changes acceptance criteria, never moves a card and never bumps the
  board version twice: one mutation, one version.
- This is the whole of the coupling between tasks and cards. A task does not know which cards name
  it, cards do not own tasks, and removing a work item never changes the task.

## Phase 2a: card conversations

A card thread is a conversation attached to one card, stored apart from `board.json` so chat never
bumps the board version:

```
board/cards/<cardId>/conversation.jsonl   append-only, one object per line
{ "seq": 7, "at": "…", "role": "sera" | "agent", "author": "Orchestrator (orch-…)", "text": "…" }
```

- `GET /api/projects/{projectId}/board/cards/{cardId}/messages?after=<seq>&limit=` returns
  `{messages, lastSeq}`; `limit` defaults to 50, max 200. Operator/paired only, `no-store`, same
  404/400 mapping as the rest of the board.
- `POST …/cards/{cardId}/messages` `{text}` appends a `sera` message (max 8 KiB, trimmed, empty
  refused) and then delivers one queued message to the project's orchestrator naming the card, so
  it can answer or delegate. Delivery is best effort: the appended message is the record even if the
  orchestrator is paused or closed, and the next answer or a later read sees it.
- `card_reply` appends an `agent` message as the calling agent. The thread is the conversation of
  record; the orchestrator's own transcript stays its own.
- One event per message: `{type:"card-message", projectId, cardId, seq}`. The UI appends without a
  refetch and loads older pages on demand.
- Answering is the project orchestrator's job by default. It may delegate to a task agent it
  spawns with the card as its brief, which is the existing mechanism; no card owns an agent and no
  per-card orchestrator is created.
- A thread is never deleted with the card: archiving keeps it readable through the same routes.
- Bounded context: a wake names the card, its column, its acceptance counts and the last few
  messages, not the whole board or the card's history.

## Phase plan

1. **Phase 1 (now):** store, API, tools, board and card detail UI, activity history, tests.
2. **Phase 2:** card conversations with the orchestrator, structured decision requests in the
   inbox, explicit start/pause/resume, task and session association shown in the card, evidence
   from test runs attached mechanically, completion rules (autonomous by default, optional human
   acceptance).
3. **Phase 3:** cross-project decision inbox and overview, cost attribution per card, configurable
   workflow automation, event-driven orchestration that replaces polling.

## Non-goals

- Reimplementing Jira/Trello: no boards per team, no custom fields engine, no permissions model
  beyond Marten's existing operator/agent authority, no card types.
- Changing how agents are spawned, messaged or scheduled from board state. Automation that does
  this, if ever added, must be explicit configuration on the board, not inferred from column names.
- Storing conversation transcripts inside `board.json`; conversations belong to agents.
