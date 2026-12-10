/** The decision inbox: what an open decision is, and how answering one changes the list. */

import type { BoardCard, BoardDecisionOption, DecisionInboxItem } from './api';

/** The three ids that name one decision on one card; a decision id is only unique within its card. */
export interface DecisionKey {
  projectId: string;
  cardId: string;
  decisionId: string;
}

/** The same decision, however it is spelled: an inbox row or a `decision-answered` event. */
export const sameDecision = (a: DecisionKey, b: DecisionKey) =>
  a.projectId === b.projectId && a.cardId === b.cardId && a.decisionId === b.decisionId;

/**
 * The list without the decision that was just answered. Answered decisions are no longer open, so the
 * inbox drops the row; everything else keeps the order the server served, which is blocking first.
 */
export function withoutDecision(list: DecisionInboxItem[], answered: DecisionKey): DecisionInboxItem[] {
  const kept = list.filter(item => !sameDecision(item, answered));
  return kept.length === list.length ? list : kept;
}

/** How many open decisions are waiting, and how many of those block their card. */
export function decisionCounts(list: DecisionInboxItem[] | null) {
  const open = list ?? [];
  return { open: open.length, blocking: open.filter(item => item.blocking === true).length };
}

/** What the card recorded for an answer: the option label, and any words the person added after it. */
export function recordedAnswer(card: BoardCard | undefined, decisionId: string, fallback: string): string {
  const recorded = card?.decisions?.find(decision => decision.id === decisionId)?.answer;
  return (recorded ?? '').trim() || fallback;
}

/**
 * What sending this answer will record, for the brief confirmation the inbox shows while the row
 * leaves: the chosen option's label, and the words if there are any.
 */
export function answerExpectation(options: BoardDecisionOption[] | undefined, choice: number | null, text: string): string {
  const label = choice !== null ? (options ?? [])[choice]?.label ?? '' : '';
  const words = text.trim();
  if (label && words) return `${label} — ${words}`;
  return label || words;
}