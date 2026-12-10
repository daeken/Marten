import { useCallback, useEffect, useRef, useState } from 'react';
import Markdown from 'react-markdown';
import remarkGfm from 'remark-gfm';
import { AgentSummary, Api, ApiError, BoardAcceptance, BoardCard, BoardCardDetail, BoardCardPatch, BoardData, BoardDecision, BoardWorkAdd, isConflict, Project } from './api';
import { isAcceptanceMet } from './Board';
import { CardThread } from './CardThread';
import { AUTOMATIC_EVIDENCE_TITLE, isAutomaticEvidence, WORK_KINDS, workAgentStatus, workKind, workLabel, workTarget, workTitle } from './work';

const time = (iso?: string) => iso ? new Date(iso).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' }) : '';

/** Markdown without raw HTML, matching how App.tsx renders transcripts. */
function MarkdownText({ text }: { text: string }) {
  return (
    <div className="md">
      <Markdown remarkPlugins={[remarkGfm]} components={{ a: ({ node: _, ...props }) => <a {...props} target="_blank" rel="noreferrer" /> }}>
        {text}
      </Markdown>
    </div>
  );
}

function Section({ title, children, count }: { title: string; children: React.ReactNode; count?: number }) {
  return (
    <section className="card-section">
      <h3>{title}{count !== undefined && <span className="badge">{count}</span>}</h3>
      {children}
    </section>
  );
}

function MarkdownField({ label, value, editing, onChange }: { label: string; value: string; editing: boolean; onChange: (value: string) => void }) {
  const [preview, setPreview] = useState(false);
  if (!editing)
    return <Section title={label}>{value.trim() ? <MarkdownText text={value} /> : <p className="muted small">Nothing written yet.</p>}</Section>;
  return (
    <Section title={label}>
      <div className="row small card-md-modes">
        <button className={`small ${preview ? '' : 'on'}`} onClick={() => setPreview(false)}>Write</button>
        <button className={`small ${preview ? 'on' : ''}`} onClick={() => setPreview(true)}>Preview</button>
      </div>
      {preview
        ? (value.trim() ? <MarkdownText text={value} /> : <p className="muted small">Nothing to preview.</p>)
        : <textarea rows={7} value={value} aria-label={label} placeholder={`${label} (Markdown)`} onChange={e => onChange(e.target.value)} />}
    </Section>
  );
}

type Draft = {
  title: string;
  description: string;
  spec: string;
  progress: string;
  labels: string;
  priority: string;
  acceptance: { id: string; text: string; state: string }[];
};

const draftFrom = (card: BoardCardDetail): Draft => ({
  title: card.title,
  description: card.description ?? '',
  spec: card.spec ?? '',
  progress: card.progress ?? '',
  labels: (card.labels ?? []).join(', '),
  priority: card.priority == null ? '' : String(card.priority),
  acceptance: (card.acceptance ?? []).map(a => ({ id: a.id, text: a.text, state: a.state })),
});

const decisionOpen = (d: BoardDecision) => (d.state ?? 'open') === 'open';

/** The selected card: reading view plus the edits, evidence, decisions and work that write back. */
export function CardDetail({ api, project, cardId, version, agents = [], messageSeq, onBack, onOpenCard, onChanged }: {
  api: Api; project: Project; cardId: string; version: number; agents?: AgentSummary[];
  /** Newest conversation seq the socket has reported for this card. */
  messageSeq?: number;
  onBack: () => void; onOpenCard?: (cardId: string) => void; onChanged?: () => void;
}) {
  const [card, setCard] = useState<BoardCardDetail | null>(null);
  const [board, setBoard] = useState<BoardData | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState<Draft | null>(null);
  const request = useRef(0);
  const seenVersion = useRef(version);

  const load = useCallback(async (quiet = false) => {
    const ticket = ++request.current;
    if (!quiet) setLoading(true);
    try {
      const data = await api.boardCard(project.id, cardId);
      if (ticket !== request.current) return;
      setCard(data);
      setError(null);
    } catch (e) {
      if (ticket === request.current) setError(`Could not load the card: ${(e as Error).message}`);
    } finally {
      if (ticket === request.current) setLoading(false);
    }
  }, [api, project.id, cardId]);

  useEffect(() => { setCard(null); setEditing(false); setDraft(null); setNotice(null); void load(); }, [load]);
  useEffect(() => {
    let alive = true;
    api.board(project.id, { includeArchived: true }).then(data => { if (alive) setBoard(data); }).catch(() => {});
    return () => { alive = false; };
  }, [api, project.id, version]);
  useEffect(() => {
    if (version <= seenVersion.current) return;
    seenVersion.current = version;
    void load(true);
  }, [version, load]);

  // Every mutation response lands here, so the board behind the panel can refresh even without a socket event.
  const applyCard = (next: BoardCard) => {
    setCard(current => current ? { ...current, ...next } : current);
    onChanged?.();
  };

  const explain = async (e: unknown, action: string) => {
    if (isConflict(e)) {
      setNotice('Someone changed this card since you loaded it. The newer version has been loaded; review your edits against it, then save again or discard them.');
      await load(true);
    } else {
      setError(`${action}: ${e instanceof ApiError ? e.message : String((e as Error).message ?? e)}`);
    }
  };

  /** PATCH with the card's last known updatedAt, so a concurrent edit surfaces as a 409, not an overwrite. */
  const save = async (patch: BoardCardPatch): Promise<boolean> => {
    if (!card) return false;
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const next = await api.updateCard(project.id, card.id, { ...patch, expectedUpdatedAt: card.updatedAt });
      applyCard(next);
      void load(true);
      return true;
    } catch (e) {
      await explain(e, 'Could not save the card');
      return false;
    } finally {
      setBusy(false);
    }
  };

  const startEditing = () => {
    if (!card) return;
    setDraft(draftFrom(card));
    setEditing(true);
    setNotice(null);
  };

  const saveDraft = async () => {
    if (!card || !draft) return;
    const priorityText = draft.priority.trim();
    const priority = priorityText === '' ? null : Number(priorityText);
    if (priority !== null && !Number.isFinite(priority)) { setError('Priority must be a number, or empty.'); return; }
    const ok = await save({
      title: draft.title.trim() || card.title,
      description: draft.description.trim() ? draft.description : null,
      spec: draft.spec.trim() ? draft.spec : null,
      progress: draft.progress.trim() ? draft.progress : null,
      labels: draft.labels.split(',').map(l => l.trim()).filter(Boolean),
      priority,
      acceptance: draft.acceptance.filter(a => a.text.trim()).map(a => ({ ...(a.id ? { id: a.id } : {}), text: a.text.trim(), state: a.state })),
    });
    if (ok) { setEditing(false); setDraft(null); }
  };

  const toggleAcceptance = async (item: BoardAcceptance) => {
    if (!card) return;
    const acceptance = (card.acceptance ?? []).map(a => a.id === item.id
      ? { id: a.id, text: a.text, state: isAcceptanceMet(a.state) ? 'pending' : 'met' }
      : { id: a.id, text: a.text, state: a.state });
    await save({ acceptance });
  };

  const setArchived = async (archived: boolean) => {
    if (!card) return;
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      applyCard(await api.archiveCard(project.id, card.id, archived));
      void load(true);
    } catch (e) {
      await explain(e, archived ? 'Could not archive the card' : 'Could not restore the card');
    } finally {
      setBusy(false);
    }
  };

  const addEvidence = async (evidence: { kind: string; target: string; summary?: string | null }) => {
    if (!card) return false;
    setBusy(true); setError(null); setNotice(null);
    try {
      applyCard(await api.addEvidence(project.id, card.id, evidence));
      void load(true);
      return true;
    } catch (e) {
      await explain(e, 'Could not add evidence');
      return false;
    } finally { setBusy(false); }
  };

  const attachWork = async (work: BoardWorkAdd) => {
    if (!card) return false;
    setBusy(true); setError(null); setNotice(null);
    try {
      applyCard(await api.attachWork(project.id, card.id, work));
      void load(true);
      return true;
    } catch (e) {
      await explain(e, 'Could not attach the work');
      return false;
    } finally { setBusy(false); }
  };

  const detachWork = async (work: { kind: string; target: string }) => {
    if (!card) return false;
    setBusy(true); setError(null); setNotice(null);
    try {
      applyCard(await api.detachWork(project.id, card.id, work));
      void load(true);
      return true;
    } catch (e) {
      await explain(e, 'Could not detach the work item');
      return false;
    } finally { setBusy(false); }
  };

  const askDecision = async (decision: { question: string; context?: string | null; options: { label: string; description: string }[]; recommendation?: string | null; blocking: boolean }) => {
    if (!card) return false;
    setBusy(true); setError(null); setNotice(null);
    try {
      applyCard(await api.askDecision(project.id, card.id, decision));
      void load(true);
      return true;
    } catch (e) {
      await explain(e, 'Could not open the decision');
      return false;
    } finally { setBusy(false); }
  };

  const answerDecision = async (decision: BoardDecision, answer: { choice?: number | null; text?: string }) => {
    if (!card) return false;
    setBusy(true); setError(null); setNotice(null);
    try {
      applyCard(await api.answerDecision(project.id, card.id, decision.id, {
        choice: answer.choice ?? undefined,
        text: answer.text?.trim() || undefined,
      }));
      void load(true);
      return true;
    } catch (e) {
      await explain(e, 'Could not answer the decision');
      return false;
    } finally { setBusy(false); }
  };

  const columnTitle = card ? (board?.columns.find(c => c.id === card.columnId)?.title ?? card.columnId) : '';
  const cardTitle = (id: string) => board?.cards.find(c => c.id === id)?.title ?? id;

  return (
    <aside className="card-detail" aria-label={card ? `Card: ${card.title}` : 'Card'}>
      <header className="card-detail-head">
        <button className="link small" onClick={onBack} title="Back to the board">← Board</button>
        {card && <span className="muted small">{columnTitle}</span>}
        {card?.archived && <span className="tag">archived</span>}
      </header>
      {notice && <div className="banner" role="status">{notice}
        {editing && <button className="link small" onClick={() => { setEditing(false); setDraft(null); setNotice(null); }}>Discard my edits</button>}
      </div>}
      {error && <div className="banner" role="alert">{error}</div>}
      {!card && loading && <p className="muted">Loading card…</p>}
      {!card && !loading && !error && <p className="muted">This card is not available.</p>}
      {card && <>
        <div className="card-detail-title">
          {editing && draft
            ? <input className="card-title-input" value={draft.title} aria-label="Card title" onChange={e => setDraft({ ...draft, title: e.target.value })} />
            : <h2>{card.title}</h2>}
          <div className="card-detail-actions">
            {editing
              ? <>
                  <button className="primary small" disabled={busy} onClick={() => void saveDraft()}>Save</button>
                  <button className="small" disabled={busy} onClick={() => { setEditing(false); setDraft(null); }}>Cancel</button>
                </>
              : <button className="small" disabled={busy} onClick={startEditing}>Edit</button>}
            <button className="small" disabled={busy} onClick={() => void setArchived(!card.archived)}>{card.archived ? 'Restore' : 'Archive'}</button>
          </div>
        </div>
        <div className="card-detail-meta small muted">
          <code>{card.id}</code>
          <span>priority {card.priority ?? '—'}</span>
          <span>updated {time(card.updatedAt)}{card.updatedBy ? ` by ${card.updatedBy}` : ''}</span>
          {card.parentId && <button className="link small" onClick={() => onOpenCard?.(card.parentId!)}>parent: {cardTitle(card.parentId)}</button>}
        </div>

        {editing && draft && (
          <Section title="Labels and priority">
            <label className="card-field">Labels<input value={draft.labels} placeholder="comma separated" onChange={e => setDraft({ ...draft, labels: e.target.value })} /></label>
            <label className="card-field">Priority<input value={draft.priority} inputMode="numeric" placeholder="lower is more important; empty for none" onChange={e => setDraft({ ...draft, priority: e.target.value })} /></label>
          </Section>
        )}
        {!editing && (card.labels?.length ?? 0) > 0 && (
          <div className="bc-labels card-labels">{card.labels!.map(label => <span key={label} className="bc-label">{label}</span>)}</div>
        )}

        <MarkdownField label="Description" value={editing && draft ? draft.description : card.description ?? ''}
          editing={editing && !!draft} onChange={description => setDraft(d => d && { ...d, description })} />
        <MarkdownField label="Specification" value={editing && draft ? draft.spec : card.spec ?? ''}
          editing={editing && !!draft} onChange={spec => setDraft(d => d && { ...d, spec })} />

        <Section title="Acceptance criteria" count={(card.acceptance ?? []).length}>
          <ul className="acceptance">
            {(editing && draft ? draft.acceptance : card.acceptance ?? []).map((item, index) => (
              <li key={`${item.id || 'new'}-${index}`} className={isAcceptanceMet(item.state) ? 'met' : ''}>
                <input type="checkbox" checked={isAcceptanceMet(item.state)} disabled={!editing && busy}
                  aria-label={item.text || 'Acceptance criterion'}
                  onChange={() => {
                    if (editing && draft) {
                      const acceptance = draft.acceptance.map((a, i) => i === index ? { ...a, state: isAcceptanceMet(a.state) ? 'pending' : 'met' } : a);
                      setDraft({ ...draft, acceptance });
                    } else if (item.id) void toggleAcceptance(item);
                  }} />
                {editing && draft
                  ? <>
                      <input className="acceptance-text" value={item.text} aria-label="Criterion text"
                        onChange={e => setDraft({ ...draft, acceptance: draft.acceptance.map((a, i) => i === index ? { ...a, text: e.target.value } : a) })} />
                      <button className="link small" aria-label="Remove criterion"
                        onClick={() => setDraft({ ...draft, acceptance: draft.acceptance.filter((_, i) => i !== index) })}>×</button>
                    </>
                  : <span>{item.text}</span>}
              </li>
            ))}
          </ul>
          {(editing && draft ? draft.acceptance.length : (card.acceptance ?? []).length) === 0 && <p className="muted small">No criteria yet.</p>}
          {editing && draft && <button className="small" onClick={() => setDraft({ ...draft, acceptance: [...draft.acceptance, { id: '', text: '', state: 'pending' }] })}>+ Criterion</button>}
        </Section>

        <Section title="Progress summary">
          {editing && draft
            ? <textarea rows={3} value={draft.progress} aria-label="Progress summary" placeholder="Where the work stands right now" onChange={e => setDraft({ ...draft, progress: e.target.value })} />
            : card.progress ? <p className="card-progress">{card.progress}</p> : <p className="muted small">Nothing reported yet.</p>}
        </Section>

        <EvidenceSection evidence={card.evidence ?? []} busy={busy} onAdd={addEvidence} />
        <DecisionsSection decisions={card.decisions ?? []} busy={busy} onAsk={askDecision} onAnswer={answerDecision} />
        <WorkSection work={card.work ?? []} agents={agents} busy={busy} onAttach={attachWork} onDetach={detachWork} />

        <Section title="Dependencies and links" count={(card.dependencies?.length ?? 0) + (card.links?.length ?? 0)}>
          <ul className="card-links">
            {(card.dependencies ?? []).map((d, i) => {
              const id = typeof d === 'string' ? d : d.cardId;
              return <li key={`dep-${id}-${i}`}><span className="tag">depends on</span>{' '}
                <button className="link small" onClick={() => onOpenCard?.(id)}>{cardTitle(id)}</button></li>;
            })}
            {(card.links ?? []).map((link, i) => (
              <li key={`link-${i}`}><span className="tag">{link.kind}</span>{' '}
                {/^https?:\/\//.test(link.target)
                  ? <a href={link.target} target="_blank" rel="noreferrer">{link.title || link.target}</a>
                  : <code>{link.title || link.target}</code>}</li>
            ))}
          </ul>
          {(card.dependencies?.length ?? 0) + (card.links?.length ?? 0) === 0 && <p className="muted small">No dependencies or links.</p>}
        </Section>

        <CardThread api={api} projectId={project.id} cardId={card.id} messageSeq={messageSeq} />

        <Section title="Recent history" count={card.history?.length ?? 0}>
          {(card.history ?? []).length === 0 && <p className="muted small">No recorded activity.</p>}
          <ul className="card-history">
            {[...(card.history ?? [])].reverse().map((entry, i) => (
              <li key={`${entry.at}-${i}`}>
                <span className="muted small">{time(entry.at)}</span>{' '}
                <span className="small">{entry.summary ?? entry.action}</span>
                {entry.actor && <span className="muted small"> · {entry.actor}</span>}
                {entry.reason && <div className="muted small">{entry.reason}</div>}
              </li>
            ))}
          </ul>
        </Section>
      </>}
    </aside>
  );
}

function EvidenceSection({ evidence, busy, onAdd }: {
  evidence: NonNullable<BoardCard['evidence']>; busy: boolean;
  onAdd: (evidence: { kind: string; target: string; summary?: string | null }) => Promise<boolean>;
}) {
  const [form, setForm] = useState({ kind: '', target: '', summary: '' });
  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!form.kind.trim() || !form.target.trim()) return;
    if (await onAdd({ kind: form.kind.trim(), target: form.target.trim(), summary: form.summary.trim() || null })) setForm({ kind: '', target: '', summary: '' });
  };
  return (
    <Section title="Evidence" count={evidence.length}>
      {evidence.length === 0 && <p className="muted small">No evidence attached.</p>}
      <ul className="card-evidence">
        {evidence.map((item, i) => (
          <li key={item.id ?? i}>
            <span className="tag">{item.kind}</span>{' '}
            {isAutomaticEvidence(item) &&
              <span className="tag auto" title={AUTOMATIC_EVIDENCE_TITLE}>automatic</span>}{' '}
            <code>{item.target}</code>
            {item.summary && <div className="small">{item.summary}</div>}
            <div className="muted small">{item.by ?? ''}{item.at ? ` · ${time(item.at)}` : ''}</div>
          </li>
        ))}
      </ul>
      <form className="card-form" onSubmit={submit}>
        <input value={form.kind} placeholder="kind (commit, test, url…)" aria-label="Evidence kind" onChange={e => setForm({ ...form, kind: e.target.value })} />
        <input value={form.target} placeholder="target (sha, path, url)" aria-label="Evidence target" onChange={e => setForm({ ...form, target: e.target.value })} />
        <input value={form.summary} placeholder="summary (optional)" aria-label="Evidence summary" onChange={e => setForm({ ...form, summary: e.target.value })} />
        <button type="submit" className="small" disabled={busy || !form.kind.trim() || !form.target.trim()}>Add evidence</button>
      </form>
    </Section>
  );
}

function DecisionsSection({ decisions, busy, onAsk, onAnswer }: {
  decisions: BoardDecision[]; busy: boolean;
  onAsk: (decision: { question: string; context?: string | null; options: { label: string; description: string }[]; recommendation?: string | null; blocking: boolean }) => Promise<boolean>;
  onAnswer: (decision: BoardDecision, answer: { choice?: number | null; text?: string }) => Promise<boolean>;
}) {
  const [form, setForm] = useState({ question: '', context: '', recommendation: '', blocking: false, options: [{ label: '', description: '' }, { label: '', description: '' }] });
  const [answers, setAnswers] = useState<Record<string, { choice: number | null; text: string }>>({});
  const [asking, setAsking] = useState(false);
  const open = decisions.filter(decisionOpen);
  const answered = decisions.filter(d => !decisionOpen(d));
  const validOptions = form.options.filter(o => o.label.trim());
  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!form.question.trim() || validOptions.length === 0) return;
    if (await onAsk({ question: form.question.trim(), context: form.context.trim() || null, recommendation: form.recommendation.trim() || null, blocking: form.blocking, options: validOptions.map(o => ({ label: o.label.trim(), description: o.description.trim() })) })) {
      setForm({ question: '', context: '', recommendation: '', blocking: false, options: [{ label: '', description: '' }, { label: '', description: '' }] });
      setAsking(false);
    }
  };
  const answerFor = (id: string) => answers[id] ?? { choice: null, text: '' };
  const setAnswer = (id: string, patch: Partial<{ choice: number | null; text: string }>) => setAnswers(a => ({ ...a, [id]: { ...answerFor(id), ...patch } }));
  const submitAnswer = async (decision: BoardDecision) => {
    const answer = answerFor(decision.id);
    if (answer.choice === null && !answer.text.trim()) return;
    if (await onAnswer(decision, answer)) setAnswers(a => { const { [decision.id]: _, ...rest } = a; return rest; });
  };
  const decisionBody = (d: BoardDecision) => (
    <>
      <MarkdownText text={d.question} />
      {d.context && <div className="q-context small"><MarkdownText text={d.context} /></div>}
      {(d.options ?? []).length > 0 && (
        <ul className="decision-options">
          {(d.options ?? []).map((o, i) => <li key={i}><strong>{o.label}</strong>{o.description ? ` — ${o.description}` : ''}</li>)}
        </ul>
      )}
      {d.recommendation && <div className="small muted">Recommendation: {d.recommendation}</div>}
      {d.blocking && <span className="tag warn">blocking</span>}
    </>
  );
  return (
    <Section title="Decisions" count={decisions.length}>
      {open.length === 0 && answered.length === 0 && <p className="muted small">No decisions recorded.</p>}
      {open.length > 0 && <h4 className="muted small">Open</h4>}
      {open.map(d => {
        const answer = answerFor(d.id);
        return (
          <div key={d.id} className={`card-decision ${d.blocking ? 'blocking' : ''}`}>
            {decisionBody(d)}
            <div className="decision-answer">
              {(d.options ?? []).length > 0 && <div className="decision-choices">
                {(d.options ?? []).map((o, i) => (
                  <label key={i} className="check small">
                    <input type="radio" name={`answer-${d.id}`} value={i} checked={answer.choice === i} onChange={() => setAnswer(d.id, { choice: i })} /> {o.label}
                  </label>
                ))}
              </div>}
              <div className="row">
                <input value={answer.text} placeholder="Answer, or add a note" aria-label={`Answer for: ${d.question}`} onChange={e => setAnswer(d.id, { text: e.target.value })} />
                <button className="small" disabled={busy || (answer.choice === null && !answer.text.trim())} onClick={() => void submitAnswer(d)}>Answer</button>
              </div>
            </div>
          </div>
        );
      })}
      {answered.length > 0 && <h4 className="muted small">Answered</h4>}
      {answered.map(d => (
        <div key={d.id} className="card-decision answered">
          {decisionBody(d)}
          <div className="q-answer small">{d.answer || 'Answered.'}</div>
        </div>
      ))}
      {asking
        ? <form className="card-form" onSubmit={submit}>
            <textarea rows={2} value={form.question} placeholder="Question for whoever owns this card" aria-label="Decision question" onChange={e => setForm({ ...form, question: e.target.value })} />
            <textarea rows={2} value={form.context} placeholder="Context (optional)" aria-label="Decision context" onChange={e => setForm({ ...form, context: e.target.value })} />
            {form.options.map((o, i) => (
              <div className="row" key={i}>
                <input value={o.label} placeholder={`Option ${i + 1}`} aria-label={`Option ${i + 1} label`} onChange={e => setForm({ ...form, options: form.options.map((x, j) => j === i ? { ...x, label: e.target.value } : x) })} />
                <input value={o.description} placeholder="When to choose it" aria-label={`Option ${i + 1} description`} onChange={e => setForm({ ...form, options: form.options.map((x, j) => j === i ? { ...x, description: e.target.value } : x) })} />
              </div>
            ))}
            <div className="row">
              <button type="button" className="link small" onClick={() => setForm({ ...form, options: [...form.options, { label: '', description: '' }] })}>+ Option</button>
            </div>
            <input value={form.recommendation} placeholder="Recommendation (optional)" aria-label="Decision recommendation" onChange={e => setForm({ ...form, recommendation: e.target.value })} />
            <label className="check small"><input type="checkbox" checked={form.blocking} onChange={e => setForm({ ...form, blocking: e.target.checked })} /> Blocking</label>
            <div className="row">
              <button type="submit" className="small" disabled={busy || !form.question.trim() || validOptions.length === 0}>Ask</button>
              <button type="button" className="link small" onClick={() => setAsking(false)}>Cancel</button>
            </div>
          </form>
        : <button className="small" onClick={() => setAsking(true)}>Ask a decision</button>}
    </Section>
  );
}

/** What each kind of target looks like, so the attach form says what it wants. */
const WORK_PLACEHOLDERS: Record<string, string> = {
  task: 'task number, e.g. 12', session: 'session id', agent: 'agent id', commit: 'commit sha', pr: 'PR number', url: 'https://…',
};

function WorkSection({ work, agents, busy, onAttach, onDetach }: {
  work: NonNullable<BoardCard['work']>; agents: AgentSummary[]; busy: boolean;
  onAttach: (work: BoardWorkAdd) => Promise<boolean>;
  onDetach: (work: { kind: string; target: string }) => Promise<boolean>;
}) {
  const [form, setForm] = useState({ kind: 'task', target: '', title: '' });
  const name = (id: string) => agents.find(a => a.id === id)?.name ?? id;
  // The datalist keeps suggesting agents, and now also offers the ones this card already names.
  const known = [...new Set([...agents.map(a => a.id), ...work.filter(w => workKind(w) === 'agent').map(w => workTarget(w)).filter(Boolean)])];
  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!form.kind.trim() || !form.target.trim()) return;
    if (await onAttach({ kind: form.kind.trim(), target: form.target.trim(), title: form.title.trim() || null })) setForm({ ...form, target: '', title: '' });
  };
  return (
    <Section title="Work items" count={work.length}>
      {work.length === 0 && <p className="muted small">No agent work attached yet.</p>}
      <ul className="card-work">
        {work.map((item, i) => {
          const kind = workKind(item), target = workTarget(item), label = workLabel(item, name), note = workTitle(item);
          // Phase 2d: what the agent serving this row is doing now, straight from the served card.
          const status = workAgentStatus(item, agents);
          // A phase 1 row never carried a kind or target the board could match, so only rows the
          // store actually addresses can be detached.
          const addressed = Boolean(item.kind?.trim()) && Boolean(target);
          return (
            <li key={`${kind}-${target || i}`}>
              <div className="card-work-head">
                <span className="tag work-kind">{kind}</span>
                <span className="card-work-target" title={target || label}>{label}</span>
                {addressed && <button className="link small card-work-detach" disabled={busy} aria-label={`Detach ${label}`}
                  title="Remove this work item from the card; the task or session itself is untouched"
                  onClick={() => void onDetach({ kind, target })}>Detach</button>}
              </div>
              {status && (
                <div className={`card-work-status ${status.status}`}>
                  <span className={`dot ${status.status}`} aria-hidden="true" />
                  <span className="card-work-state">{status.label}</span>
                  {status.detail && <span className="muted">— {status.detail}</span>}
                  {status.task && <span className="muted">on {status.task}</span>}
                </div>
              )}
              {note && <div className="small">{note}</div>}
              {item.at && <div className="muted small">{time(item.at)}</div>}
            </li>
          );
        })}
      </ul>
      <form className="card-form" onSubmit={submit}>
        <div className="row">
          <select value={form.kind} aria-label="Work kind" onChange={e => setForm({ ...form, kind: e.target.value })}>
            {WORK_KINDS.map(kind => <option key={kind} value={kind}>{kind}</option>)}
          </select>
          <input value={form.target} list="card-detail-agents" placeholder={WORK_PLACEHOLDERS[form.kind] ?? 'target'}
            aria-label="Work target" onChange={e => setForm({ ...form, target: e.target.value })} />
        </div>
        <datalist id="card-detail-agents">{known.map(id => <option key={id} value={id}>{name(id)}</option>)}</datalist>
        <input value={form.title} placeholder="title (optional)" aria-label="Work title" onChange={e => setForm({ ...form, title: e.target.value })} />
        <button type="submit" className="small" disabled={busy || !form.target.trim()}>Attach work</button>
      </form>
    </Section>
  );
}
