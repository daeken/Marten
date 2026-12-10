/** The overview's pure readings: how a project tile says what it holds and how fresh it is. */

import type { OverviewColumn, OverviewData, OverviewProject } from './api';

/** Which of the three things a tile can say about a project. */
export type OverviewState = 'board' | 'no-board' | 'unavailable';

/**
 * A project with no board and one whose board could not be read are different facts and read differently; every
 * other project renders its counts.
 */
export function overviewState(project: OverviewProject): OverviewState {
  if (project.unavailable) return 'unavailable';
  if (project.hasBoard === false) return 'no-board';
  return 'board';
}

/** The columns worth showing as counts: in board position order, with a title and a number. */
export function overviewColumns(project: OverviewProject): OverviewColumn[] {
  return [...(project.columns ?? [])]
    .filter(column => Boolean(column.title))
    .sort((a, b) => (a.position ?? 0) - (b.position ?? 0));
}

/** "3/5" for acceptance; empty when a project has no criteria, so no tile claims an empty bar is progress. */
export function acceptanceText(project: OverviewProject): string {
  const acceptance = project.acceptance;
  if (!acceptance || !acceptance.total) return '';
  return `${acceptance.met}/${acceptance.total}`;
}

/** The share of acceptance criteria met, 0 to 100, for the bar beside the text. */
export function acceptancePercent(project: OverviewProject): number {
  const acceptance = project.acceptance;
  if (!acceptance || !acceptance.total) return 0;
  return Math.max(0, Math.min(100, Math.round((acceptance.met / acceptance.total) * 100)));
}

const plural = (count: number, one: string, many = `${one}s`) => `${count} ${count === 1 ? one : many}`;

/**
 * How long ago something moved, in words a person reads without arithmetic: "just now", "5 minutes ago",
 * "2 hours ago", "3 days ago"; older than a month becomes the date itself.
 */
export function relativeTime(iso?: string | null, now: number = Date.now()): string {
  if (!iso) return '';
  const then = Date.parse(iso);
  if (Number.isNaN(then)) return '';
  const seconds = Math.round((now - then) / 1000);
  if (seconds < 45) return 'just now';
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${plural(minutes, 'minute')} ago`;
  const hours = Math.round(minutes / 60);
  if (hours < 24) return `${plural(hours, 'hour')} ago`;
  const days = Math.round(hours / 24);
  if (days < 7) return `${plural(days, 'day')} ago`;
  if (days < 30) return `${plural(Math.round(days / 7), 'week')} ago`;
  return new Date(then).toLocaleDateString([], { month: 'short', day: 'numeric' });
}

/** The header line's three totals, as the server reports them. */
export function overviewTotals(data: OverviewData): string {
  const projects = data.projects.length;
  const blocking = data.blockingDecisions ?? 0;
  const working = data.agentsWorking ?? 0;
  return [plural(projects, 'project'), `${plural(blocking, 'blocking decision')}`, `${plural(working, 'agent')} working`].join(' · ');
}

/**
 * When a project last moved: the board's own update, or the freshest board activity the server counted, whichever
 * is later. A tile never claims a board is fresher than it is.
 */
export function lastMoved(project: OverviewProject): string | null {
  const times = [project.updatedAt, project.lastActivity]
    .map(iso => (iso ? Date.parse(iso) : Number.NaN))
    .filter(time => !Number.isNaN(time));
  if (times.length === 0) return null;
  return new Date(Math.max(...times)).toISOString();
}
