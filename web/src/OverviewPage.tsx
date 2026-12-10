import { OverviewData, OverviewProject } from './api';
import { acceptancePercent, acceptanceText, lastMoved, overviewColumns, overviewState, overviewTotals, relativeTime } from './overview';

/**
 * Every project's board at a glance: where each one stands and what is waiting on Sera (docs/kanban.md phase 3a).
 * It renders the one response it is given — no per-project calls, no polling — and everything it offers is plain
 * navigation into a board, which the shell performs.
 */
export function OverviewPage({ data, error, onOpenProject, onReload }: {
  data: OverviewData | null; error?: string | null;
  onOpenProject: (projectId: string) => void; onReload: () => void;
}) {
  const projects = data?.projects ?? [];
  return (
    <div className="page">
      <div className="doc wide">
        <h2>Overview</h2>
        {data && <p className="muted small overview-totals">{overviewTotals(data)}</p>}
        {error && (
          <div className="banner overview-error" role="alert">
            Couldn’t read the overview: {error} <button className="small" onClick={onReload}>Retry</button>
          </div>
        )}
        {!data && !error && <p className="muted">Reading the boards…</p>}
        {/* An error is its own explanation; an empty list only means something when the read succeeded. */}
        {data && projects.length === 0 && (
          <p className="muted">No projects yet — each one gets a tile here as soon as it exists.</p>
        )}
        {projects.length > 0 && (
          <div className="overview-grid">
            {projects.map(project => <ProjectTile key={project.projectId} project={project} onOpen={() => onOpenProject(project.projectId)} />)}
          </div>
        )}
      </div>
    </div>
  );
}

/** One project. A board opens on a click; a project without one says so rather than showing empty counts. */
function ProjectTile({ project, onOpen }: { project: OverviewProject; onOpen: () => void }) {
  const state = overviewState(project);
  if (state !== 'board') return (
    <article className={`overview-project ${state}`} aria-label={project.name}>
      <header className="overview-project-head">
        <h3 className="overview-name">{project.name}</h3>
      </header>
      <p className="muted small">
        {state === 'no-board'
          ? 'No board yet — this project has no cards to show.'
          : 'This board could not be read. The other projects are unaffected.'}
      </p>
    </article>
  );

  const columns = overviewColumns(project);
  const acceptance = acceptanceText(project);
  const blocking = project.blockingDecisions ?? 0;
  const moved = lastMoved(project);
  const cards = project.cards;
  return (
    <article className="overview-project" aria-label={project.name}
      // The whole tile is a target for the mouse; the button inside it is the one a keyboard reaches.
      onClick={event => { if (!(event.target as Element).closest('button')) onOpen(); }}>
      <header className="overview-project-head">
        <h3 className="overview-name">{project.name}</h3>
        {blocking > 0 && <span className="tag warn" title={`${blocking} decision${blocking === 1 ? '' : 's'} waiting on you`}>{blocking} blocking</span>}
      </header>
      {(project.labels?.length ?? 0) > 0 && (
        <div className="overview-labels">{project.labels!.map(label => <span key={label} className="tag">{label}</span>)}</div>
      )}
      {columns.length > 0 ? (
        <ul className="overview-columns">
          {columns.map(column => (
            <li key={column.id} title={`${column.title}: ${column.cardCount} card${column.cardCount === 1 ? '' : 's'}`}>
              <span className="overview-column-title">{column.title}</span>
              <span className="overview-column-count">{column.cardCount}</span>
            </li>
          ))}
        </ul>
      ) : <p className="muted small">No columns yet.</p>}
      {acceptance && (
        <div className="overview-acceptance">
          <span className="overview-bar" aria-hidden="true"><span style={{ width: `${acceptancePercent(project)}%` }} /></span>
          <span className="muted small">{acceptance} accepted</span>
        </div>
      )}
      <footer className="overview-project-foot">
        <span className="muted small">
          {moved ? `Updated ${relativeTime(moved)}` : 'No activity yet'}
          {cards ? ` · ${cards.total} card${cards.total === 1 ? '' : 's'}` : ''}
          {cards && cards.archived > 0 ? ` · ${cards.archived} archived` : ''}
        </span>
        <button className="link small" onClick={event => { event.stopPropagation(); onOpen(); }}>Open board</button>
      </footer>
    </article>
  );
}
