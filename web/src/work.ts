/** Work items and evidence: how a card's kinds and targets read to a person. */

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

/**
 * Evidence Marten appends by itself when a task's completion check passed. Only the task-completion
 * hook sets `automatic`, so hand-added evidence of any kind, including `test`, stays ordinary.
 */
export const isAutomaticEvidence = (evidence: { automatic?: boolean | null }) => evidence.automatic === true;

export const AUTOMATIC_EVIDENCE_TITLE = 'Added by Marten when a task\'s completion check passed';
