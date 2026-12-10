import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { JSDOM } from 'jsdom';
import { act, createElement } from 'react';
import { Api } from '../src/api';
import { App } from '../src/App';
import { OverviewPage } from '../src/OverviewPage';
import { acceptancePercent, acceptanceText, lastMoved, overviewState, overviewTotals, relativeTime } from '../src/overview';

const dom = new JSDOM('<!doctype html><main></main>', { url: 'http://localhost/' });
globalThis.window = dom.window;
globalThis.document = dom.window.document;
globalThis.localStorage = dom.window.localStorage;
globalThis.location = dom.window.location;
globalThis.history = dom.window.history;
globalThis.IS_REACT_ACT_ENVIRONMENT = true;
const { createRoot } = await import('react-dom/client');
const main = document.querySelector('main');

/** The real clock, for fixtures whose age the page reads with `Date.now()`: "1 hour ago" stays true as the test runs. */
const ago = seconds => new Date(Date.now() - seconds * 1000).toISOString();

/** One project as the overview route serves it; overrides make a no-board or unreadable one. */
const project = (overrides = {}) => ({
  projectId: 'p-1', name: 'Marten', labels: ['repo'], hasBoard: true,
  version: 4, updatedAt: ago(3600),
  columns: [
    { id: 'col-doing', title: 'Doing', position: 1, cardCount: 3, archivedCount: 0 },
    { id: 'col-backlog', title: 'Backlog', position: 0, cardCount: 2, archivedCount: 0 },
  ],
  cards: { total: 7, open: 5, archived: 2 },
  acceptance: { met: 2, total: 5 }, blockingDecisions: 0,
  // Activity older than the last board edit, so a tile that prefers the freshest fact is visible in the text.
  lastActivity: ago(7200),
  ...overrides,
});

async function until(check) {
  for (let i = 0; i < 100; i++) {
    if (check()) return;
    await act(() => delay(10));
  }
  assert.ok(check(), 'Expected the UI to settle');
}

function mount(t, element) {
  const prior = globalThis.fetch;
  const root = createRoot(main);
  t.after(async () => { await act(() => root.unmount()); globalThis.fetch = prior; });
  return { root, render: (next = element) => act(() => root.render(next)) };
}

const click = element => act(() => element.click());
const tiles = () => [...main.querySelectorAll('.overview-project')];
const tile = name => tiles().find(t => t.getAttribute('aria-label') === name);
const button = (text, scope = main) => [...scope.querySelectorAll('button')].find(b => b.textContent.trim() === text);
const navRow = (name, scope = main) => [...scope.querySelectorAll('button.agent')].find(b => b.querySelector('.name')?.textContent === name);

/** A fixed clock, so "2 hours ago" is a fact and not a race with the test. */
const now = Date.parse('2026-12-10T12:00:00Z');
const at = seconds => new Date(now - seconds * 1000).toISOString();

test('relativeTime says how long ago in words, in the singular and the plural', () => {
  assert.equal(relativeTime(at(10), now), 'just now');
  assert.equal(relativeTime(at(60), now), '1 minute ago');
  assert.equal(relativeTime(at(5 * 60), now), '5 minutes ago');
  assert.equal(relativeTime(at(3600), now), '1 hour ago');
  assert.equal(relativeTime(at(2 * 3600), now), '2 hours ago');
  assert.equal(relativeTime(at(86400), now), '1 day ago');
  assert.equal(relativeTime(at(3 * 86400), now), '3 days ago');
  assert.equal(relativeTime(at(14 * 86400), now), '2 weeks ago');
  assert.match(relativeTime(at(90 * 86400), now), /^[A-Z][a-z]{2} \d{1,2}$/, 'older than a month reads as the date');
  assert.equal(relativeTime(null, now), '', 'nothing to say without a time');
  assert.equal(relativeTime('not a date', now), '');
});

test('a project is a board, a boardless project or an unreadable one', () => {
  assert.equal(overviewState(project()), 'board');
  assert.equal(overviewState(project({ hasBoard: false })), 'no-board');
  assert.equal(overviewState(project({ unavailable: true })), 'unavailable');
  assert.equal(overviewState(project({ hasBoard: false, unavailable: true })), 'unavailable', 'unreadable wins over absent');
});

test('acceptance reads as a fraction and a bounded percentage', () => {
  assert.equal(acceptanceText(project()), '2/5');
  assert.equal(acceptancePercent(project()), 40);
  assert.equal(acceptanceText(project({ acceptance: { met: 3, total: 0 } })), '', 'no criteria is not 0/0');
  assert.equal(acceptancePercent(project({ acceptance: null })), 0);
  assert.equal(acceptancePercent(project({ acceptance: { met: 9, total: 5 } })), 100, 'the bar never overflows');
});

test('the totals line counts projects, blocking decisions and working agents', () => {
  assert.equal(overviewTotals({ projects: [project()], blockingDecisions: 0, agentsWorking: 1 }),
    '1 project · 0 blocking decisions · 1 agent working');
  assert.equal(overviewTotals({ projects: [project(), project({ projectId: 'p-2' })], blockingDecisions: 2, agentsWorking: 0 }),
    '2 projects · 2 blocking decisions · 0 agents working');
  assert.equal(overviewTotals({ projects: [] }), '0 projects · 0 blocking decisions · 0 agents working');
});

test('a board is as fresh as its freshest fact, and older than neither', () => {
  assert.equal(lastMoved(project()), ago(3600), 'the later of the board edit and its activity');
  assert.equal(lastMoved(project({ updatedAt: '2026-12-01T00:00:00Z', lastActivity: '2026-12-09T00:00:00Z' })),
    new Date('2026-12-09T00:00:00Z').toISOString(), 'activity after the last board edit wins');
  assert.equal(lastMoved(project({ updatedAt: null, lastActivity: null })), null);
});

test('a board tile shows its columns as counts, its acceptance and its age', async t => {
  const opened = [];
  const { render } = mount(t, createElement(OverviewPage, {
    data: { projects: [project()], blockingDecisions: 0, agentsWorking: 0 },
    onOpenProject: id => opened.push(id), onReload: () => {},
  }));
  await render();

  const card = tile('Marten');
  assert.ok(card, 'one tile per project');
  assert.equal(main.querySelectorAll('.overview-project').length, 1);
  assert.equal(card.querySelector('.overview-name').textContent, 'Marten');
  assert.deepEqual([...card.querySelectorAll('.overview-labels .tag')].map(e => e.textContent), ['repo']);
  assert.deepEqual([...card.querySelectorAll('.overview-columns li')].map(li => li.textContent),
    ['Backlog2', 'Doing3'], 'columns read in board position order with their counts');
  assert.equal(card.querySelector('.overview-acceptance').textContent, '2/5 accepted');
  assert.equal(card.querySelector('.overview-bar span').style.width, '40%');
  assert.match(card.querySelector('.overview-project-foot').textContent, /Updated 1 hour ago · 7 cards · 2 archived/,
    'the newest of the board and its activity, not the older one');
  assert.equal(card.querySelector('.tag.warn'), null, 'no blocking decisions, nothing to call out');

  await click(card);
  assert.deepEqual(opened, ['p-1'], 'the whole tile opens the board');
  await click(button('Open board', card));
  assert.deepEqual(opened, ['p-1', 'p-1'], 'the button opens it once, not twice');
});

test('blocking decisions are called out only when there are some', async t => {
  const { render } = mount(t, createElement(OverviewPage, {
    data: { projects: [project({ projectId: 'p-1', name: 'Marten', blockingDecisions: 2 }), project({ projectId: 'p-2', name: 'Digest', blockingDecisions: 0 })] },
    onOpenProject: () => {}, onReload: () => {},
  }));
  await render();
  const tag = tile('Marten').querySelector('.tag.warn');
  assert.equal(tag.textContent, '2 blocking');
  assert.match(tag.getAttribute('title'), /2 decisions waiting on you/);
  assert.equal(tile('Digest').querySelector('.tag.warn'), null);
});

test('a project with no board explains itself, and an unreadable board does not look broken', async t => {
  const opened = [];
  const { render } = mount(t, createElement(OverviewPage, {
    data: { projects: [project({ projectId: 'p-2', name: 'Fresh', hasBoard: false, columns: undefined, cards: undefined, acceptance: undefined }),
      project({ projectId: 'p-3', name: 'Broken', unavailable: true })] },
    onOpenProject: id => opened.push(id), onReload: () => {},
  }));
  await render();

  const fresh = tile('Fresh');
  assert.ok(fresh.classList.contains('no-board'));
  assert.match(fresh.textContent, /No board yet/);
  assert.equal(fresh.querySelector('.overview-acceptance'), null, 'no counts to show');
  assert.equal(button('Open board', fresh), undefined, 'nothing to open');
  await click(fresh);
  assert.deepEqual(opened, [], 'a boardless tile goes nowhere');

  const broken = tile('Broken');
  assert.ok(broken.classList.contains('unavailable'));
  assert.match(broken.textContent, /could not be read/);
  assert.match(main.textContent, /2 projects/, 'the header still counts every project');
});

test('with no projects at all the page says so rather than showing an empty grid', async t => {
  const { render } = mount(t, createElement(OverviewPage, {
    data: { projects: [], blockingDecisions: 0, agentsWorking: 0 }, onOpenProject: () => {}, onReload: () => {},
  }));
  await render();
  assert.match(main.textContent, /No projects yet/);
  assert.equal(main.querySelectorAll('.overview-project').length, 0);
  assert.equal(main.querySelector('.overview-grid'), null);
});

test('the header counts every project, its blocking decisions and the agents working', async t => {
  const { render } = mount(t, createElement(OverviewPage, {
    data: { projects: [project(), project({ projectId: 'p-2', name: 'Digest' })], blockingDecisions: 1, agentsWorking: 2 },
    onOpenProject: () => {}, onReload: () => {},
  }));
  await render();
  assert.equal(main.querySelector('.overview-totals').textContent, '2 projects · 1 blocking decision · 2 agents working');
});

test('a failed read offers a retry instead of an empty page', async t => {
  let reloads = 0;
  const { render } = mount(t, createElement(OverviewPage, {
    data: null, error: 'the board store is unavailable', onOpenProject: () => {}, onReload: () => { reloads += 1; },
  }));
  await render();
  const alert = main.querySelector('[role=alert]');
  assert.match(alert.textContent, /Couldn’t read the overview: the board store is unavailable/);
  assert.equal(main.querySelector('.overview-grid'), null, 'no half-filled grid');
  await click(button('Retry', alert));
  assert.equal(reloads, 1);
  assert.doesNotMatch(main.textContent, /No projects yet/, 'a failed read does not claim there are no projects');
  assert.doesNotMatch(main.textContent, /Reading the boards…/, 'a failed read is not still loading');
});

test('the shell offers the overview, and a tile lands on that project\'s board', async t => {
  dom.window.localStorage.setItem('marten.token', 't');
  const status = {
    auth: { connected: false, signingIn: false }, backends: [], config: {},
    agents: [], projects: [{ id: 'p-1', name: 'Marten', created: '2026-12-01T00:00:00Z', bindings: [], worktreesByDefault: false, paused: false, spentToday: 0 }],
    inbox: 0, openQuestions: 0, paused: false,
  };
  const prior = globalThis.fetch;
  globalThis.fetch = async (path, options = {}) => {
    if (path === '/api/status') return Response.json(status);
    if (path === '/api/overview') return Response.json({ projects: [project()], blockingDecisions: 1, agentsWorking: 0 });
    if (path === '/api/decisions') return Response.json([]);
    if (path === '/api/inbox') return Response.json([]);
    if (path === '/api/pair/devices') return Response.json({ enabled: false, requiresTailscaleEnrollment: false, devices: [] });
    if (path.startsWith('/api/projects/p-1/board')) return Response.json({ version: 1, columns: [], cards: [] });
    return Response.json({});
  };
  const realEvents = Api.prototype.events;
  Api.prototype.events = function () { return () => {}; };
  t.after(() => { Api.prototype.events = realEvents; globalThis.fetch = prior; });

  const { render } = mount(t, createElement(App));
  await render();
  await until(() => main.querySelector('.sidebar'));
  const sidebar = main.querySelector('.sidebar');
  assert.ok(navRow('Overview', sidebar), 'the overview is reachable from the sidebar');

  await click(navRow('Overview', sidebar));
  await until(() => tile('Marten'));
  assert.equal(main.querySelector('.mobile-title').textContent, 'Overview');
  assert.equal(main.querySelector('.overview-totals').textContent, '1 project · 1 blocking decision · 0 agents working');
  assert.equal(main.querySelector('.overview-bar span').style.width, '40%');

  await click(tile('Marten'));
  await until(() => !main.querySelector('.overview-grid'));
  assert.equal(main.querySelector('.mobile-title').textContent, 'Board', 'a tile opens the project board');
  assert.ok(main.querySelector('.board-page'));
});
