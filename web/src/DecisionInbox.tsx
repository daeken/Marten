import { useEffect, useState } from 'react';
import Markdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { Api, DecisionInboxItem } from './api';
import { answerExpectation, recordedAnswer } from './decisions';

/** How long the answer that just left the inbox stays on screen. */
export const CONFIRM_MS = 8000;

const when = (iso?: string) => iso ? new Date(iso).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';
const keyOf = (item: DecisionInboxItem) => `${item.projectId}:${item.cardId}:${item.decisionId}`;
const message = (e: unknown) => (e as Error)?.message || String(e);

/** A question Markdown, as agents write it, minus the parts a list cannot use. */
function MarkdownText({ text }: { text: string }) {
  return (
    <div className="md">
      <Markdown remarkPlugins={[remarkGfm]} components={{ a: ({ node: _, ...props }) => <a {...props} target="_blank" rel="noreferrer" /> }}>
        {text}
      </Markdown>
    </div>
  );
}

/** The option the recommendation names, when it names one rather than saying something about the choice. */
const recommendedIndex = (item: DecisionInboxItem) => {
  const recommendation = (item.recommendation ?? '').trim().toLowerCase();
  if (!recommendation) return -1;
  return (item.options ?? []).findIndex(o => o.label.trim().toLowerCase() === recommendation);
};

/**
 * The cross-project decision inbox: every open decision Marten is waiting on a person to answer.
 * Decisions arrive sorted by the server (blocking first, then oldest) and are shown in that order;
 * answering posts the ordinary card route, so the inbox grants nothing beyond the card itself.
 */
export function DecisionInbox({ api, items, error, onAnswered, onOpenCard, onReload }: {
  api: Api;
  items: DecisionInboxItem[] | null;
  error?: string | null;
  onAnswered: (item: DecisionInboxItem, recorded: string) => void;
  onOpenCard?: (projectId: string, cardId: string) => void;
  onReload?: () => void;
}) {
  const [drafts, setDrafts] = useState<Record<string, { choice: number | null; text: string }>>({});
  const [sending, setSending] = useState<string | null>(null);
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [confirmed, setConfirmed] = useState<string | null>(null);

  useEffect(() => {
    if (confirmed === null) return;
    const timer = setTimeout(() => setConfirmed(null), CONFIRM_MS);
    return () => clearTimeout(timer);
  }, [confirmed]);

  const draftFor = (key: string) => drafts[key] ?? { choice: null, text: '' };
  const setDraft = (key: string, patch: Partial<{ choice: number | null; text: string }>) =>
    setDrafts(current => ({ ...current, [key]: { ...draftFor(key), ...patch } }));

  const send = async (item: DecisionInboxItem) => {
    const key = keyOf(item);
    const draft = draftFor(key);
    if (sending !== null || (draft.choice === null && !draft.text.trim())) return;
    setSending(key);
    setErrors(({ [key]: _, ...rest }) => rest);
    try {
      const card = await api.answerDecision(item.projectId, item.cardId, item.decisionId, {
        choice: draft.choice ?? undefined,
        text: draft.text.trim() || undefined,
      });
      // What the card recorded is the truth; the draft is only a guess at it if the card comes back without it.
      const recorded = recordedAnswer(card, item.decisionId, answerExpectation(item.options, draft.choice, draft.text));
      setDrafts(({ [key]: _, ...rest }) => rest);
      setConfirmed(recorded);
      onAnswered(item, recorded);
    } catch (e) {
      // The row stays, with what went wrong under it: a failed answer is never a lost question.
      setErrors(current => ({ ...current, [key]: message(e) }));
    } finally {
      setSending(null);
    }
  };

  if (items === null)
    return <div className="decision-inbox">{error
      ? <div role="alert" className="banner small">Could not read the decision inbox: {error}
          {onReload && <button className="link small" onClick={onReload}>Retry</button>}</div>
      : <div className="muted small">Loading decisions…</div>}</div>;

  return (
    <section className="decision-inbox" aria-label="Open decisions">
      <div className="decision-inbox-head">
        <h3>Waiting on your decision</h3>
        {items.length > 0 && <span className="badge">{items.length}</span>}
      </div>
      {confirmed !== null && <div className="banner small" role="status">Answered: {confirmed}</div>}
      {error && <div role="alert" className="banner small">Could not refresh the decision inbox: {error}</div>}
      {items.length === 0 && <div className="muted">Nothing is waiting on your decision.</div>}
      {items.map(item => {
        const key = keyOf(item);
        const draft = draftFor(key);
        const recommendation = (item.recommendation ?? '').trim();
        const recommended = recommendedIndex(item);
        const busy = sending === key;
        const card = `${item.projectId}:${item.cardId}`;
        return (
          <article key={key} className={`inbox-decision ${item.blocking ? 'blocking' : ''}`} data-decision={card} aria-label={item.question}>
            <div className="inbox-decision-head small">
              <span className="tag">{item.projectName}</span>
              <button className="link" onClick={() => onOpenCard?.(item.projectId, item.cardId)} title="Open this card">{item.cardTitle}</button>
              {item.blocking && <span className="tag warn">blocking</span>}
              {item.at && <span className="muted inbox-decision-when">{when(item.at)}</span>}
            </div>
            <div className="inbox-decision-question"><MarkdownText text={item.question} /></div>
            {item.context && <div className="q-context small"><MarkdownText text={item.context} /></div>}
            {(item.options ?? []).length > 0 && (
              <div className="decision-choices" role="group" aria-label={`Options for: ${item.question}`}>
                {(item.options ?? []).map((option, index) => (
                  <button key={index} type="button" className={`decision-choice ${draft.choice === index ? 'on' : ''}`}
                    aria-pressed={draft.choice === index} title={option.description || option.label}
                    onClick={() => setDraft(key, { choice: draft.choice === index ? null : index })}>
                    <span className="decision-choice-label">{option.label}</span>
                    {index === recommended && <span className="tag recommended">recommended</span>}
                    {option.description && <span className="decision-choice-detail">{option.description}</span>}
                  </button>
                ))}
              </div>
            )}
            {recommendation && recommended < 0 && <div className="small muted">Recommended: {recommendation}</div>}
            <div className="decision-reply">
              <input value={draft.text} placeholder={recommended >= 0 ? 'Add a note, or answer in your own words' : 'Answer in your own words'}
                aria-label={`Answer for: ${item.question}`} disabled={busy}
                onChange={e => setDraft(key, { text: e.target.value })} />
              <button className="small primary" disabled={busy || (draft.choice === null && !draft.text.trim())}
                onClick={() => void send(item)}>{busy ? 'Sending…' : 'Answer'}</button>
            </div>
            {errors[key] && <div role="alert" className="error small">{errors[key]}</div>}
          </article>
        );
      })}
    </section>
  );
}