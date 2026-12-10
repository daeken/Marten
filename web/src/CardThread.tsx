import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { Api, CardMessage } from './api';

/** The newest page a card opens with, and the server's cap for every page (docs/kanban.md phase 2a). */
export const THREAD_PAGE = 50;
export const THREAD_MAX = 200;
/** The server refuses a message longer than 8 KiB of UTF-8. */
export const MESSAGE_LIMIT = 8 * 1024;

/**
 * Card control is a message, not a mutation (docs/kanban.md phase 2d): each control posts exactly this
 * text through the conversation route and nothing else, so the thread and the card's history record who
 * asked for what. The orchestrator decides what any of it means for its agents and tasks.
 */
export const WORK_CONTROLS = [
  { key: 'start', text: 'Start work on this card' },
  { key: 'pause', text: 'Pause the work on this card' },
  { key: 'resume', text: 'Resume the work on this card' },
] as const;

const KiB = 1024;

/** Bytes of UTF-8 the server will store, which is what its limit counts. */
export const messageBytes = (text: string) => new TextEncoder().encode(text).length;

/** Empty drafts do not send, and neither do over-long or in-flight ones. */
export const canSend = (text: string, sending = false) =>
  !sending && text.trim().length > 0 && messageBytes(text.trim()) <= MESSAGE_LIMIT;

/** Merge ascending pages, newest wins on a repeated seq, so paging and catch-up never duplicate a message. */
export function mergeMessages(a: CardMessage[], b: CardMessage[]): CardMessage[] {
  const bySeq = new Map<number, CardMessage>();
  for (const message of a) bySeq.set(message.seq, message);
  for (const message of b) bySeq.set(message.seq, message);
  return [...bySeq.values()].sort((x, y) => x.seq - y.seq);
}

/**
 * The cursor that asks for the page just before the oldest message held. `after` is forward-only, so
 * an older page is the window that ends there; an append-only log's seqs are dense, so the window
 * is exactly the previous `limit` messages.
 */
export const olderAfter = (oldestSeq: number, limit = THREAD_MAX) => Math.max(0, oldestSeq - limit - 1);

const stamp = (iso?: string) => iso
  ? new Date(iso).toLocaleString([], { month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit' })
  : '';

/** A card's conversation: the last page on open, live appends from the socket, older pages on demand. */
export function CardThread({ api, projectId, cardId, messageSeq }: {
  api: Api; projectId: string; cardId: string; messageSeq?: number;
}) {
  const [messages, setMessages] = useState<CardMessage[]>([]);
  const [hasOlder, setHasOlder] = useState(false);
  const [loading, setLoading] = useState(true);
  const [loadingOlder, setLoadingOlder] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [draft, setDraft] = useState('');
  const [sending, setSending] = useState(false);
  const [sendError, setSendError] = useState<string | null>(null);
  /** The control message in flight, if any; the controls stay disabled until it lands or fails. */
  const [control, setControl] = useState<string | null>(null);
  const [controlError, setControlError] = useState<string | null>(null);
  const request = useRef(0);
  /** Highest seq merged so far: the `after` cursor for catching up. */
  const seq = useRef(0);
  /** Whether an initial page has landed, so an event catch-up is not run against an empty pane. */
  const loaded = useRef(false);
  /** The newest seq the socket has announced, for the read that may race it. */
  const latest = useRef(messageSeq);
  latest.current = messageSeq;
  const list = useRef<HTMLDivElement>(null);
  /** Whether the list is scrolled to the bottom, so a live message may follow the reader down. */
  const stick = useRef(true);
  const olderHeight = useRef<{ height: number; top: number } | null>(null);

  const mergeIn = useCallback((incoming: CardMessage[]) => {
    if (incoming.length === 0) return;
    seq.current = Math.max(seq.current, ...incoming.map(m => m.seq));
    setMessages(current => mergeMessages(current, incoming));
  }, []);

  /** Forward catch-up from the newest seq held; a page that comes back full means the gap was wider. */
  const catchUp = useCallback(async () => {
    for (let page = 0; page < 4; page++) {
      const next = await api.cardMessages(projectId, cardId, { after: seq.current, limit: THREAD_MAX });
      mergeIn(next.messages);
      if (next.messages.length < THREAD_MAX) return;
    }
  }, [api, projectId, cardId, mergeIn]);

  const load = useCallback(async () => {
    const ticket = ++request.current;
    setLoading(true);
    try {
      const page = await api.cardMessages(projectId, cardId, { limit: THREAD_PAGE });
      if (ticket !== request.current) return;
      seq.current = Math.max(seq.current, page.lastSeq ?? 0, ...page.messages.map(m => m.seq));
      setMessages(current => mergeMessages(current, page.messages));
      setHasOlder(page.messages.length >= THREAD_PAGE);
      setError(null);
      loaded.current = true;
      // An event that arrived before or during this read is only newer than what it returned.
      if ((latest.current ?? 0) > seq.current) void catchUp().catch(() => {});
    } catch (e) {
      if (ticket === request.current) setError(`Could not load the conversation: ${(e as Error).message}`);
    } finally {
      if (ticket === request.current) setLoading(false);
    }
  }, [api, projectId, cardId, catchUp]);

  useEffect(() => {
    seq.current = 0;
    loaded.current = false;
    setMessages([]);
    setError(null);
    setSendError(null);
    stick.current = true;
    void load();
  }, [load]);

  // One event per message carries only its seq, so a live append is a windowed read from where we are.
  useEffect(() => {
    if (messageSeq === undefined || !loaded.current || messageSeq <= seq.current) return;
    void catchUp().catch(() => { /* the next event, or reopening the card, retries */ });
  }, [messageSeq, catchUp]);

  const loadOlder = async () => {
    const first = messages[0];
    if (!first || loadingOlder) return;
    setLoadingOlder(true);
    setError(null);
    const element = list.current;
    if (element) olderHeight.current = { height: element.scrollHeight, top: element.scrollTop };
    try {
      let page = await api.cardMessages(projectId, cardId, { after: olderAfter(first.seq), limit: THREAD_MAX });
      let added = page.messages.filter(m => m.seq < first.seq).length;
      if (added === 0 && first.seq > 1) {
        // A thread whose seqs are not dense defeats that window; the first page still walks from the start.
        page = await api.cardMessages(projectId, cardId, { after: 0, limit: THREAD_MAX });
        added = page.messages.filter(m => m.seq < first.seq).length;
      }
      mergeIn(page.messages);
      setHasOlder(added > 0 && page.messages.length >= THREAD_MAX);
    } catch (e) {
      olderHeight.current = null;
      setError(`Could not load older messages: ${(e as Error).message}`);
    } finally {
      setLoadingOlder(false);
    }
  };

  useLayoutEffect(() => {
    const element = list.current;
    if (!element) return;
    const prior = olderHeight.current;
    if (prior) {
      // Keep the reader on the message they were reading when a page lands above it.
      olderHeight.current = null;
      element.scrollTop = element.scrollHeight - prior.height + prior.top;
    } else if (stick.current) {
      element.scrollTop = element.scrollHeight;
    }
  }, [messages]);

  /**
   * Post one fixed control message. It travels the same route as a typed message, so what the thread shows
   * is exactly the record the orchestrator receives; the card itself is not touched.
   */
  const sendControl = async (text: string) => {
    if (control !== null) return;
    setControl(text);
    setControlError(null);
    try {
      const posted = await api.postCardMessage(projectId, cardId, text);
      if (posted && typeof posted.seq === 'number' && typeof posted.text === 'string') mergeIn([posted as CardMessage]);
      void catchUp().catch(() => { /* the message is on the card; the next read or event shows it */ });
    } catch (e) {
      setControlError(`Could not send “${text}”: ${(e as Error).message}`);
    } finally {
      setControl(null);
    }
  };

  const text = draft.trim();
  const bytes = messageBytes(text);
  const over = bytes > MESSAGE_LIMIT;

  const send = async () => {
    if (!canSend(draft, sending)) return;
    setSending(true);
    setSendError(null);
    let posted: Partial<CardMessage> | undefined;
    try {
      posted = await api.postCardMessage(projectId, cardId, text);
    } catch (e) {
      // The draft stays, so the message can be sent again without retyping it.
      setSendError(`Could not send the message: ${(e as Error).message}`);
      setSending(false);
      return;
    }
    // The body is not specified; merge it only when it is the whole appended message.
    if (posted && typeof posted.seq === 'number' && typeof posted.text === 'string') mergeIn([posted as CardMessage]);
    setDraft('');
    setSending(false);
    void catchUp().catch(() => {});
  };

  return (
    <section className="card-section card-thread" aria-label="Card conversation">
      <h3>Conversation{messages.length > 0 && <span className="badge">{messages.length}</span>}</h3>
      {error && <div className="banner" role="alert">{error}</div>}
      {loading && messages.length === 0 && <p className="muted small">Loading the conversation…</p>}
      {!loading && !error && messages.length === 0 &&
        <p className="muted small">Nothing said on this card yet. Write below to talk about it.</p>}
      {hasOlder && <button className="link small card-thread-older" disabled={loadingOlder} onClick={() => void loadOlder()}>
        {loadingOlder ? 'Loading older messages…' : 'Load older messages'}
      </button>}
      {messages.length > 0 &&
        <div className="card-msgs" ref={list} onScroll={() => {
          const element = list.current;
          if (element) stick.current = element.scrollHeight - element.scrollTop - element.clientHeight < 48;
        }}>
          {/* Role classes are prefixed: a bare `.agent` is the sidebar's agent row. */}
          {messages.map((message, index) => (
            <article key={message.seq ?? `${message.at}-${index}`} className={`card-msg ${message.role === 'sera' ? 'card-msg-sera' : 'card-msg-agent'}`}>
              <div className="card-msg-meta small muted">
                <span className="card-msg-author">{message.author || (message.role === 'sera' ? 'Sera' : 'Agent')}</span>
                <span>{stamp(message.at)}</span>
              </div>
              <div className="card-msg-text">{message.text}</div>
            </article>
          ))}
        </div>}
      <div className="card-controls" role="group" aria-label="Ask the orchestrator to start, pause or resume the work">
        <span className="muted small">Control the work: each button posts a message, and the orchestrator decides what runs.</span>
        <div className="row">
          {WORK_CONTROLS.map(({ key, text }) => (
            <button key={key} type="button" className="small" disabled={control !== null}
              aria-busy={control === text || undefined} onClick={() => void sendControl(text)}>{text}</button>
          ))}
        </div>
        {controlError && <div className="banner" role="alert">{controlError}</div>}
      </div>
      <form className="card-thread-composer" onSubmit={e => { e.preventDefault(); void send(); }}>
        <textarea rows={3} value={draft} aria-label="Message about this card"
          placeholder="Ask about this card, or say what to do next. Enter sends; Shift+Enter adds a line."
          onChange={e => { setDraft(e.target.value); if (sendError) setSendError(null); }}
          onKeyDown={e => {
            // Leave Enter alone while an input method is composing, as the chat composer does.
            if (e.key === 'Enter' && !e.shiftKey && !e.nativeEvent.isComposing) { e.preventDefault(); void send(); }
          }} />
        {sendError && <div className="banner" role="alert">{sendError}</div>}
        <div className="row">
          {(over || bytes > MESSAGE_LIMIT - KiB) &&
            <span className={`card-msg-count ${over ? 'over' : ''}`}>
              {over ? `${(bytes / KiB).toFixed(1)} / 8 KiB, too long` : `${(bytes / KiB).toFixed(1)} / 8 KiB`}
            </span>}
          <button type="submit" className="small primary" disabled={!canSend(draft, sending)}>{sending ? 'Sending…' : 'Send'}</button>
        </div>
      </form>
    </section>
  );
}
