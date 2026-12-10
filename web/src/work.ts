/** Work items and evidence: how a card's kinds and targets read to a person. */

import type { AgentSummary, AgentWorkStatus, Status } from './api';

/** The kinds the board records (docs/kanban.md phase 2b). */
export const WORK_KINDS = ['task', 'session', 'agent', 'commit', 'pr', 'url'] as const;

/**
 * A work item as the board serves it: phase 2b's `{kind, target, title}`, or a phase 1 board's
 * `{agentId, task, note}` until the store migrates. Both shapes have to read well.
 */
export interface WorkLike {
  kind?: string | null;
  target?: string | null;
  title?: string | null;
  agentId?: string | null;
  task?: string | null;
  note?: string | null;
  /** The live title of the task this item names, resolved by the board when it serves the card. */
  taskTitle?: string | null;
  at?: string;
  /** Live state of the agent this item names, resolved when the card is served (phase 2d). */
  agentStatus?: AgentWorkStatus | null;
}

export function workKind(item: WorkLike): string {
  const kind = item.kind?.trim().toLowerCase();
  if (kind) return kind;
  if (item.task?.trim()) return 'task';
  if (item.agentId?.trim()) return 'agent';
  return 'work';
}

export function workTarget(item: WorkLike): string {
  if (item.kind?.trim()) return item.target?.trim() ?? '';
  return item.task?.trim() || item.agentId?.trim() || '';
}

export function workTitle(item: WorkLike): string | undefined {
  const title = item.kind?.trim() ? item.title ?? item.taskTitle : item.note;
  return title?.trim() || undefined;
}

/** Seven characters is what git itself prints for a short sha. */
export const shortSha = (sha: string) => sha.trim().slice(0, 7);

/** A URL reads best as its host and path; the full address stays in the tooltip. */
export function urlLabel(value: string) {
  try {
    const url = new URL(value.trim());
    return `${url.host}${url.pathname}`.replace(/\/$/, '');
  } catch {
    // A bare host/path is already the readable form, and anything else is still worth showing.
    return value.trim();
  }
}

/** A readable label for one item; `nameOf` resolves agent ids where the UI knows the name. */
export function workLabel(item: WorkLike, nameOf: (id: string) => string = id => id): string {
  const kind = workKind(item), target = workTarget(item);
  switch (kind) {
    case 'task': return target ? `Task ${target.replace(/^#/, '')}` : 'Task';
    case 'session': return target ? `Session ${target}` : 'Session';
    case 'agent': return target ? nameOf(target) || target : 'Agent';
    case 'commit': return target ? shortSha(target) : 'Commit';
    case 'pr': return target ? `PR #${target.replace(/^#/, '')}` : 'PR';
    case 'url': return urlLabel(target);
    default: return target ? `${kind} ${target}` : kind;
  }
}

/** How each live status reads, in one place for the agent list and the cards that name an agent. */
export const AGENT_STATUS_LABELS: Record<Status, string> = {
  idle: 'Idle', running: 'Working', waiting_for_quota: 'Waiting for quota', waiting_for_network: 'Waiting for network',
  waiting_for_slot: 'Waiting for slot', paused: 'Paused', error: 'Error',
};

/** What a work row shows about the agent serving it: a status word, its status line, and what it is on. */
export interface WorkAgentStatus { status: Status; label: string; detail?: string; task?: string }

/**
 * The live status one work item carries, or nothing at all. Phase 2d serves `agentStatus` only on items
 * that name an agent — an unknown, deleted or closed agent has none, so nothing is rendered rather than
 * an empty badge. A status this build does not know is treated the same way.
 */
export function workAgentStatus(item: WorkLike, agents: AgentSummary[] = []): WorkAgentStatus | null {
  const served = item.agentStatus;
  const status = served?.status;
  if (!served || !status) return null;
  if (workKind(item) !== 'agent' && !item.agentId?.trim()) return null;
  const label = (AGENT_STATUS_LABELS as Record<string, string | undefined>)[status];
  if (!label) return null;
  const id = item.agentId?.trim() || (workKind(item) === 'agent' ? workTarget(item) : '');
  // A closed agent is still in the roster, but it is not working: the contract asks for silence.
  if (agents.find(agent => agent.id === id)?.closed) return null;
  return {
    status,
    label,
    detail: served.detail?.trim() || undefined,
    task: served.task?.trim() || undefined,
  };
}

/**
 * Evidence Marten appends by itself when a task's completion check passed. Only the task-completion
 * hook sets `automatic`, so hand-added evidence of any kind, including `test`, stays ordinary.
 */
export const isAutomaticEvidence = (evidence: { automatic?: boolean | null }) => evidence.automatic === true;

export const AUTOMATIC_EVIDENCE_TITLE = 'Added by Marten when a task\'s completion check passed';
