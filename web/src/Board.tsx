import { useCallback, useEffect, useRef, useState } from 'react';
import { Api, BoardCard, BoardCardSummary, BoardColumn, BoardData, Project } from './api';

/** Sorting is (position, id); the file order of `cards` carries no meaning. */
export function orderedCards(cards: BoardCardSummary[]): BoardCardSummary[] {
  return [...cards].sort((a, b) => a.position - b.position || a.id.localeCompare(b.id));
}

/** The sparse midpoint between two neighbours; the store renumbers when the window closes. */
export function positionBetween(above?: number, below?: number): number {
  if (above === undefined && below === undefined) return 1024;
  if (below === undefined) return above! + 1024;
  if (above === undefined) return below - 1024;
  return above + (below - above) / 2;
}

/**
 * Place a card at `index` of a column, where the index counts the cards already there and
 * therefore excludes the card being moved. Columns and cards are otherwise untouched.
 */
export function moveCardLocally(cards: BoardCardSummary[], cardId: string, columnId: string, index: number): BoardCardSummary[] {
  const card = cards.find(c => c.id === cardId);
  if (!card) return cards;
  const others = orderedCards(cards).filter(c => c.id !== cardId);
  const column = others.filter(c => c.columnId === columnId);
  const at = Math.max(0, Math.min(index, column.length));
  const position = positionBetween(column[at - 1]?.position, column[at]?.position);
  return orderedCards([...others, { ...card, columnId, position }]);
}

/**
 * The destination index for a drop, given the card the drop line sits in front of (if any).
 * Working from the neighbour id keeps the result right when search or the archived filter hides
 * cards that still hold a position in the column.
 */
export function dropIndexFor(cards: BoardCardSummary[], draggingId: string, columnId: string, neighbourId?: string): number {
  const others = orderedCards(cards).filter(c => c.id !== draggingId && c.columnId === columnId);
  if (!neighbourId) return others.length;
  const at = others.findIndex(c => c.id === neighbourId);
  return at < 0 ? others.length : at;
}

export type MoveDirection = 'up' | 'down' | 'left' | 'right';

/** Where a keyboard move would land, or null at the edge of the board. */
export function moveTarget(cards: BoardCardSummary[], columns: BoardColumn[], cardId: string, direction: MoveDirection): { columnId: string; index: number } | null {
  const card = cards.find(c => c.id === cardId);
  if (!card) return null;
  const columnAt = columns.findIndex(c => c.id === card.columnId);
  if (columnAt < 0) return null;
  const ordered = orderedCards(cards);
  const column = ordered.filter(c => c.columnId === card.columnId);
  const index = column.findIndex(c => c.id === cardId);
  if (index < 0) return null;
  if (direction === 'up') return index > 0 ? { columnId: card.columnId, index: index - 1 } : null;
  if (direction === 'down') return index < column.length - 1 ? { columnId: card.columnId, index: index + 1 } : null;
  const target = columns[direction === 'left' ? columnAt - 1 : columnAt + 1];
  if (!target) return null;
  const targetLength = ordered.filter(c => c.columnId === target.id && c.id !== cardId).length;
  return { columnId: target.id, index: Math.min(index, targetLength) };
}

/** Acceptance states are free text; only "met" counts as done in phase 1. */
export const isAcceptanceMet = (state: string) => state === 'met';

/** Fields a full card omits (a summary-shaped response) fall back to the summary we already had. */
export function summarizeCard(card: BoardCard, prior?: BoardCardSummary): BoardCardSummary {
  const acceptance = Array.isArray(card.acceptance) ? card.acceptance : null;
  const decisions = Array.isArray(card.decisions) ? card.decisions : null;
  return {
    id: card.id,
    columnId: card.columnId,
    position: card.position,
    title: card.title,
    priority: card.priority !== undefined ? card.priority : prior?.priority ?? null,
    labels: card.labels ?? prior?.labels ?? [],
    acceptance: acceptance
      ? { total: acceptance.length, met: acceptance.filter(a => isAcceptanceMet(a.state)).length }
      : prior?.acceptance ?? { total: 0, met: 0 },
    archived: card.archived !== undefined ? card.archived : prior?.archived ?? false,
    updatedAt: card.updatedAt ?? prior?.updatedAt,
    progress: card.progress !== undefined ? card.progress : prior?.progress ?? null,
    blockingDecisions: decisions
      ? decisions.filter(d => d.blocking && (d.state ?? 'open') === 'open').length
      : prior?.blockingDecisions ?? 0,
    dependencies: Array.isArray(card.dependencies)
      ? card.dependencies.map(d => typeof d === 'string' ? d : d.cardId)
      : prior?.dependencies ?? [],
    parentId: card.parentId !== undefined ? card.parentId : prior?.parentId ?? null,
  };
}

/** Search matches the title and labels, case-insensitively. */
export function matchesQuery(card: BoardCardSummary, query: string): boolean {
  const q = query.trim().toLowerCase();
  if (!q) return true;
  return card.title.toLowerCase().includes(q) || (card.labels ?? []).some(l => l.toLowerCase().includes(q));
}

const CARD_MIME = 'application/x-marten-board-card';

const priorityLabel = (p?: number | null) => p == null ? null : `P${p}`;

function cardMeta(card: BoardCardSummary, titles: Map<string, string>) {
  const acceptance = card.acceptance ?? { total: 0, met: 0 };
  const blocking = card.blockingDecisions ?? 0;
  const dependencies = card.dependencies ?? [];
  return <>
    {acceptance.total > 0 && <span className={`bc-ac ${acceptance.total > 0 && acceptance.met >= acceptance.total ? 'done' : ''}`}
      title={`${acceptance.met} of ${acceptance.total} acceptance criteria met`}>✓ {acceptance.met}/{acceptance.total}</span>}
    {blocking > 0 && <span className="bc-blocking" title={`${blocking} blocking decision${blocking === 1 ? '' : 's'} waiting`}>⚑ {blocking}</span>}
    {dependencies.length > 0 && <span className="bc-dep" title={`Depends on ${dependencies.map(id => titles.get(id) ?? id).join(', ')}`}>⇢ {dependencies.length}</span>}
  </>;
}

/** One project's board: columns, cards, drag and drop, column management, search and filter. */
export function Board({ api, project, version, refreshTick = 0, onOpenCard }: {
  api: Api; project: Project; version: number; refreshTick?: number; onOpenCard: (cardId: string) => void;
}) {
  const [board, setBoard] = useState<BoardData | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);
  const [query, setQuery] = useState('');
  const [includeArchived, setIncludeArchived] = useState(false);
  const [composing, setComposing] = useState<Record<string, string>>({});
  const [addingColumn, setAddingColumn] = useState(false);
  const [columnTitle, setColumnTitle] = useState('');
  const [renaming, setRenaming] = useState<{ id: string; title: string } | null>(null);
  const [deleting, setDeleting] = useState<{ id: string; cards: number; target: string } | null>(null);
  const [dragging, setDragging] = useState<string | null>(null);
  const [drop, setDrop] = useState<{ columnId: string; index: number } | null>(null);
  const [menuFor, setMenuFor] = useState<string | null>(null);
  const request = useRef(0);

  const applyBoard = (data: BoardData) => {
    // Events and refetches can overtake each other; never move the view backwards.
    setBoard(current => current && current.version > data.version ? current : data);
    setError(null);
  };

  const load = useCallback(async (quiet = false) => {
    const ticket = ++request.current;
    if (!quiet) setLoading(true);
    try {
      const data = await api.board(project.id, { includeArchived });
      if (ticket !== request.current) return;
      applyBoard(data);
    } catch (e) {
      if (ticket === request.current) setError(`Could not load the board: ${(e as Error).message}`);
    } finally {
      if (ticket === request.current) setLoading(false);
    }
  }, [api, project.id, includeArchived]);

  useEffect(() => { setBoard(null); setMenuFor(null); setDrop(null); }, [api, project.id]);
  useEffect(() => { void load(); }, [load, refreshTick]);
  useEffect(() => {
    if (version > (board?.version ?? 0)) void load(true);
  }, [version, board?.version, load]);

  const fail = async (message: string, e: unknown) => {
    setError(`${message}: ${(e as Error).message}`);
    await load(true);
  };

  const move = async (cardId: string, columnId: string, index: number) => {
    if (!board) return;
    const current = board.cards;
    const next = moveCardLocally(current, cardId, columnId, index);
    const moved = next.find(c => c.id === cardId);
    if (!moved) return;
    setMenuFor(null);
    setDrop(null);
    setBoard({ ...board, cards: next });
    try {
      const card = await api.moveCard(project.id, cardId, { columnId, position: Math.round(moved.position) });
      setBoard(b => b && { ...b, cards: b.cards.map(c => c.id === cardId ? summarizeCard(card, c) : c) });
    } catch (e) {
      await fail('Could not move the card', e);
    }
  };

  const dropCard = (columnId: string, visibleCards: BoardCardSummary[]) => {
    const cardId = dragging;
    if (!cardId || !drop || drop.columnId !== columnId) { setDragging(null); setDrop(null); return; }
    setDragging(null);
    const at = Math.min(drop.index, visibleCards.length);
    setDrop(null);
    const neighbour = at < visibleCards.length ? visibleCards[at].id : undefined;
    void move(cardId, columnId, dropIndexFor(board?.cards ?? [], cardId, columnId, neighbour));
  };

  const addCard = async (columnId: string) => {
    const title = (composing[columnId] ?? '').trim();
    if (!title) return;
    setComposing(c => ({ ...c, [columnId]: '' }));
    try {
      const card = await api.createCard(project.id, { title, columnId });
      setBoard(b => b && { ...b, cards: [...b.cards, summarizeCard(card)] });
      setError(null);
    } catch (e) {
      setComposing(c => ({ ...c, [columnId]: title }));
      setError(`Could not add the card: ${(e as Error).message}`);
    }
  };

  const addColumn = async () => {
    const title = columnTitle.trim();
    if (!title) return;
    try {
      applyBoard(await api.createColumn(project.id, { title, position: board?.columns.length ?? 0 }, includeArchived));
      setColumnTitle('');
      setAddingColumn(false);
    } catch (e) {
      setError(`Could not add the column: ${(e as Error).message}`);
    }
  };

  const renameColumn = async () => {
    if (!renaming || !renaming.title.trim()) return;
    try {
      applyBoard(await api.updateColumn(project.id, renaming.id, { title: renaming.title.trim() }, includeArchived));
      setRenaming(null);
    } catch (e) {
      setError(`Could not rename the column: ${(e as Error).message}`);
    }
  };

  const shiftColumn = async (id: string, delta: number) => {
    if (!board) return;
    const from = board.columns.findIndex(c => c.id === id);
    const to = from + delta;
    if (from < 0 || to < 0 || to >= board.columns.length) return;
    const columns = [...board.columns];
    columns.splice(to, 0, columns.splice(from, 1)[0]);
    setBoard({ ...board, columns });
    try {
      applyBoard(await api.moveColumn(project.id, id, to, includeArchived));
    } catch (e) {
      await fail('Could not move the column', e);
    }
  };

  const startDelete = async (column: BoardColumn) => {
    const visible = (board?.cards ?? []).filter(c => c.columnId === column.id).length;
    setDeleting({ id: column.id, cards: visible, target: '' });
    try {
      // Archived cards are hidden from the default read but still hold the column.
      const all = await api.board(project.id, { includeArchived: true });
      const cards = all.cards.filter(c => c.columnId === column.id).length;
      setDeleting(d => d && d.id === column.id ? { ...d, cards } : d);
    } catch { /* the visible count is still a usable lower bound */ }
  };

  const deleteColumn = async () => {
    if (!deleting) return;
    if (deleting.cards > 0 && !deleting.target) return;
    try {
      applyBoard(await api.deleteColumn(project.id, deleting.id, deleting.cards > 0 ? deleting.target : undefined, includeArchived));
      setDeleting(null);
    } catch (e) {
      setError(`Could not delete the column: ${(e as Error).message}`);
    }
  };

  const titles = new Map((board?.cards ?? []).map(c => [c.id, c.title]));
  const visibleCards = (board?.cards ?? []).filter(c => (includeArchived || !c.archived) && matchesQuery(c, query));
  const totalVisible = visibleCards.length;

  return (
    <div className="board">
      <div className="board-toolbar">
        <div className="board-heading">
          <h2>{project.name} board</h2>
          <span className="muted small">{board ? `version ${board.version}` : 'loading…'}</span>
        </div>
        <input className="board-search" type="search" value={query} onChange={e => setQuery(e.target.value)}
          placeholder="Search titles and labels" aria-label="Search cards by title or label" />
        <label className="check small"><input type="checkbox" checked={includeArchived} onChange={e => setIncludeArchived(e.target.checked)} /> Include archived</label>
        <button className="small" onClick={() => setAddingColumn(v => !v)} aria-expanded={addingColumn}>+ Column</button>
      </div>
      {error && <div className="banner" role="alert">{error} {<button className="link small" onClick={() => void load()}>Retry</button>}</div>}
      {board && totalVisible === 0 && !query && (
        <div className="board-invite">
          {board.cards.length === 0
            ? 'No cards yet. Add the first one in Backlog: a card states a human-level outcome, not a work order.'
            : 'No cards match the current filter. Clear the search or include archived cards.'}
        </div>
      )}
      {!board && loading && <div className="board-loading muted">Loading board…</div>}
      <div className="board-columns">
        {(board?.columns ?? []).map((column, columnAt) => {
          const cards = visibleCards.filter(c => c.columnId === column.id);
          const inColumn = (board?.cards ?? []).filter(c => c.columnId === column.id).length;
          const isRenaming = renaming?.id === column.id;
          const isDeleting = deleting?.id === column.id;
          return (
            <section key={column.id} className="board-col" aria-label={`${column.title} column`}
              onDragOver={e => {
                if (!dragging) return;
                e.preventDefault();
                e.dataTransfer.dropEffect = 'move';
                setDrop(current => current && current.columnId === column.id && current.index === cards.length
                  ? current : { columnId: column.id, index: cards.length });
              }}
              onDrop={e => { e.preventDefault(); dropCard(column.id, cards); }}>
              <header className="board-col-head">
                {isRenaming
                  ? <form className="board-col-rename" onSubmit={e => { e.preventDefault(); void renameColumn(); }}>
                      <input autoFocus value={renaming!.title} aria-label="Column title"
                        onChange={e => setRenaming({ id: column.id, title: e.target.value })} />
                      <button type="submit" className="small" disabled={!renaming!.title.trim()}>Save</button>
                      <button type="button" className="link small" onClick={() => setRenaming(null)}>Cancel</button>
                    </form>
                  : <h3 title={column.role ? `role: ${column.role}` : undefined}>
                      <button className="board-col-title" onClick={() => setRenaming({ id: column.id, title: column.title })}>{column.title}</button>
                      <span className="badge" title={query ? `${cards.length} of ${inColumn} cards match` : `${inColumn} cards`}>
                        {query ? `${cards.length}/${inColumn}` : inColumn}
                      </span>
                    </h3>}
                <div className="board-col-actions">
                  <button className="link small" title="Move this column left" aria-label={`Move ${column.title} left`}
                    disabled={columnAt === 0} onClick={() => void shiftColumn(column.id, -1)}>‹</button>
                  <button className="link small" title="Move this column right" aria-label={`Move ${column.title} right`}
                    disabled={columnAt === (board?.columns.length ?? 0) - 1} onClick={() => void shiftColumn(column.id, 1)}>›</button>
                  <button className="link small" title="Rename this column" aria-label={`Rename ${column.title}`}
                    onClick={() => setRenaming({ id: column.id, title: column.title })}>✎</button>
                  <button className="link small" title="Delete this column" aria-label={`Delete ${column.title}`}
                    onClick={() => void startDelete(column)}>×</button>
                </div>
              </header>
              {isDeleting && (
                <div className="board-col-confirm">
                  <div className="small">{deleting!.cards > 0
                    ? `This column holds ${deleting!.cards} card${deleting!.cards === 1 ? '' : 's'}. Move them to:`
                    : 'Delete this empty column?'}</div>
                  {deleting!.cards > 0 && (
                    <select aria-label="Target column for the cards" value={deleting!.target}
                      onChange={e => setDeleting({ ...deleting!, target: e.target.value })}>
                      <option value="">Choose a column…</option>
                      {(board?.columns ?? []).filter(c => c.id !== column.id).map(c => <option key={c.id} value={c.id}>{c.title}</option>)}
                    </select>
                  )}
                  <div className="row">
                    <button className="small" disabled={deleting!.cards > 0 && !deleting!.target} onClick={() => void deleteColumn()}>Delete column</button>
                    <button className="link small" onClick={() => setDeleting(null)}>Cancel</button>
                  </div>
                </div>
              )}
              <div className="board-col-body">
                {cards.map((card, index) => {
                  const target = (direction: MoveDirection) => moveTarget(board?.cards ?? [], board?.columns ?? [], card.id, direction);
                  return (
                    <div key={card.id} className="bcard-slot">
                      {drop && drop.columnId === column.id && drop.index === index && <div className="board-drop" aria-hidden="true" />}
                      <article className={`bcard ${card.archived ? 'archived' : ''} ${dragging === card.id ? 'dragging' : ''}`}
                        draggable tabIndex={0} aria-label={`Card ${card.title}`}
                        onDragStart={e => {
                          setDragging(card.id);
                          e.dataTransfer.effectAllowed = 'move';
                          e.dataTransfer.setData(CARD_MIME, card.id);
                        }}
                        onDragEnd={() => { setDragging(null); setDrop(null); }}
                        onDragOver={e => {
                          if (!dragging) return;
                          e.preventDefault();
                          e.stopPropagation();
                          if (dragging === card.id) { setDrop(null); return; }
                          e.dataTransfer.dropEffect = 'move';
                          const box = e.currentTarget.getBoundingClientRect();
                          const at = e.clientY < box.top + box.height / 2 ? index : index + 1;
                          setDrop(current => current && current.columnId === column.id && current.index === at
                            ? current : { columnId: column.id, index: at });
                        }}
                        onDrop={e => { e.preventDefault(); e.stopPropagation(); dropCard(column.id, cards); }}
                        onClick={() => onOpenCard(card.id)}
                        onKeyDown={e => { if (e.key === 'Enter' && e.target === e.currentTarget) { e.preventDefault(); onOpenCard(card.id); } }}>
                        <div className="bcard-top">
                          <span className="bcard-title">{card.title}</span>
                          {priorityLabel(card.priority) && <span className="bc-priority" title={`Priority ${card.priority} (lower is more important)`}>{priorityLabel(card.priority)}</span>}
                          <button className="link small bcard-menu-button" aria-label={`Card menu for ${card.title}`} aria-expanded={menuFor === card.id}
                            onClick={e => { e.stopPropagation(); setMenuFor(menuFor === card.id ? null : card.id); }}>⋯</button>
                        </div>
                        {(card.labels?.length ?? 0) > 0 && <div className="bc-labels">
                          {(card.labels ?? []).map(label => <span key={label} className="bc-label">{label}</span>)}
                        </div>}
                        <div className="bcard-meta">{cardMeta(card, titles)}{card.archived && <span className="tag">archived</span>}</div>
                        {card.progress && <div className="bcard-progress" title={card.progress}>{card.progress}</div>}
                      </article>
                      {menuFor === card.id && (
                        <div className="bcard-menu" role="menu" aria-label={`Move ${card.title}`} onClick={e => e.stopPropagation()}>
                          <button role="menuitem" onClick={() => onOpenCard(card.id)}>Open</button>
                          <button role="menuitem" disabled={!target('up')} onClick={() => { const t = target('up'); if (t) void move(card.id, t.columnId, t.index); }}>↑ Move up</button>
                          <button role="menuitem" disabled={!target('down')} onClick={() => { const t = target('down'); if (t) void move(card.id, t.columnId, t.index); }}>↓ Move down</button>
                          <button role="menuitem" disabled={!target('left')} onClick={() => { const t = target('left'); if (t) void move(card.id, t.columnId, t.index); }}>← Move left</button>
                          <button role="menuitem" disabled={!target('right')} onClick={() => { const t = target('right'); if (t) void move(card.id, t.columnId, t.index); }}>→ Move right</button>
                        </div>
                      )}
                    </div>
                  );
                })}
                {drop && drop.columnId === column.id && drop.index >= cards.length && <div className="board-drop" aria-hidden="true" />}
                {cards.length === 0 && <div className="board-col-empty muted small">{query ? 'No matching cards.' : 'No cards yet.'}</div>}
              </div>
              <form className="board-add" onSubmit={e => { e.preventDefault(); void addCard(column.id); }}>
                <input value={composing[column.id] ?? ''} placeholder={`Add card to ${column.title}`} aria-label={`Add card to ${column.title}`}
                  onChange={e => setComposing(c => ({ ...c, [column.id]: e.target.value }))}
                  onKeyDown={e => { if (e.key === 'Escape') { setComposing(c => ({ ...c, [column.id]: '' })); e.currentTarget.blur(); } }} />
                <button type="submit" className="small" disabled={!(composing[column.id] ?? '').trim()}>Add</button>
              </form>
            </section>
          );
        })}
        {addingColumn && (
          <form className="board-col board-col-new" onSubmit={e => { e.preventDefault(); void addColumn(); }}>
            <input autoFocus value={columnTitle} onChange={e => setColumnTitle(e.target.value)} placeholder="Column title" aria-label="New column title" />
            <div className="row">
              <button type="submit" className="small" disabled={!columnTitle.trim()}>Add column</button>
              <button type="button" className="link small" onClick={() => { setAddingColumn(false); setColumnTitle(''); }}>Cancel</button>
            </div>
          </form>
        )}
      </div>
    </div>
  );
}
