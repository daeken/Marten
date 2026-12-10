import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { JSDOM } from 'jsdom';
import { act, createElement } from 'react';
import { Api } from '../src/api';
import { BoardPage } from '../src/App';
import { WORK_CONTROLS } from '../src/CardThread';

const dom = new JSDOM('<!doctype html><main></main>', { url: 'http://localhost/' });
globalThis.window = dom.window;
globalThis.document = dom.window.document;
globalThis.IS_REACT_ACT_ENVIRONMENT = true;
const { createRoot } = await import('react-dom/client');
const main = document.querySelector('main');

const project = { id: 'p-1', name: 'Marten', created: '2026-12-01T00:00:00Z', bindings: [], worktreesByDefault: false, paused: false, spentToday: 0 };
const columns = [{ id: 'col-backlog', title: 'Backlog' }, { id: 'col-doing', title: 'In Progress' }];
const summary = (overrides = {}) => ({
  id: 'c-1', columnId: 'col-doing', position: 1024, title: 'Add XFS support', priority: 1, labels: [],
  acceptance: { total: 0, met: 0 }, archived: false, updatedAt: '2026-12-06T10:00:00Z',
  progress: null, blockingDecisions: 0, dependencies: [], parentId: null, ...overrides,
});
const full = (overrides = {}) => ({ ...summary(), description: null, acceptance: [], evidence: [], decisions: [], work: [], links: [], history: [], ...overrides });
const message = (seq, overrides = {}) => ({
  seq, at: `2026-12-10T10:${String(seq).padStart(2, '0')}:00Z`, role: 'sera', author: 'Sera', text: `message ${seq}`, ...overrides,
});
const agent = (id, overrides = {}) => ({
  id, kind: 'task', name: id, created: '2026-12-01T00:00:00Z', workingDirectory: '/repo', status: 'idle',
  pending: 0, abandonedRunspaces: [], nudgesStopped: false, openTasks: 0, paused: false, pausedEffective: false, ...overrides,
});

async function until(check) {
  for (let i = 0; i < 200; i++) {
    if (check()) return;
    await act(() => delay(10));
  }
  assert.ok(check(), 'Expected the UI to settle');
}

function mount(t, element) {
  const prior = globalThis.fetch;
  const root = createRoot(main);
  t.after(async () => { await act(() => root.unmount()); globalThis.fetch = prior; });
  return { render: (next = element) => act(() => root.render(next)) };
}

const click = element => act(() => element.click());
const button = text => [...main.querySelectorAll('button')].find(b => b.textContent.trim() === text);
const texts = () => [...main.querySelectorAll('.card-msg-text')].map(el => el.textContent);
const control = text => [...main.querySelectorAll('.card-controls button')].find(b => b.textContent.trim() === text);
const allControls = () => [...main.querySelectorAll('.card-controls button')];

function serve(handler) {
  const calls = [];
  globalThis.fetch = async (path, options = {}) => {
    calls.push({ path, options, body: options.body ? JSON.parse(options.body) : undefined });
    return handler(path, options);
  };
  return calls;
}

const quiet = path => /^\/api\/projects\/p-1\/board(\?|$)/.test(path);
const posts = calls => calls.filter(c => c.options.method === 'POST');

/** The card route plus a thread holding one message; every POST is left to the test. */
function cardRoutes(card, onPost) {
  return (path, options) => {
    if (quiet(path)) return Response.json({ version: 2, columns, cards: [summary()] });
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'GET') return Response.json(card);
    if (path.startsWith('/api/projects/p-1/board/cards/c-1/messages')) {
      if (options.method === 'POST') return onPost(path, options);
      return Response.json({ messages: [message(1)], lastSeq: 1 });
    }
    throw new Error(`unexpected request ${options.method} ${path}`);
  };
}

const boardPage = (agents = []) => createElement(BoardPage, {
  api: new Api('t'), project, cardId: 'c-1', version: 2, agents, messageSeqs: {},
  onOpenCard: () => {}, onBack: () => {},
});

// --- live status on a card's work ---

test('work rows show what the agent serving them is doing, and stay silent when there is nothing to say', async t => {
  const work = [
    { kind: 'agent', target: 'a-run', agentStatus: { status: 'running', detail: 'Reading the transcript', task: 'Fix the restart' } },
    { kind: 'agent', target: 'a-idle', agentStatus: { status: 'idle' } },
    { kind: 'agent', target: 'a-closed', agentStatus: { status: 'idle' } },
    { kind: 'agent', target: 'a-gone' },
    { kind: 'task', target: '12', taskTitle: 'Write the tests', agentId: 'a-run', agentStatus: { status: 'running' } },
    { kind: 'commit', target: 'abcdef1234567890', agentId: '' },
  ];
  serve(cardRoutes(full({ work }), () => Response.json(message(2))));
  const agents = [agent('a-run', { name: 'board-ui', status: 'running', statusDetail: 'Reading the transcript' }), agent('a-idle'), agent('a-closed', { closed: true })];

  const { render } = mount(t, boardPage(agents));
  await render();
  await until(() => main.querySelectorAll('.card-work li').length === work.length);

  const rows = [...main.querySelectorAll('.card-work li')];
  const statuses = rows.map(row => row.querySelector('.card-work-status'));
  assert.deepEqual(statuses.map(Boolean), [true, true, false, false, true, false],
    'only work that names a live agent says anything');

  assert.equal(statuses[0].querySelector('.card-work-state').textContent, 'Working');
  assert.equal(statuses[0].querySelector('.dot').className, 'dot running');
  assert.match(statuses[0].textContent, /Reading the transcript/);
  assert.match(statuses[0].textContent, /on Fix the restart/);
  assert.match(rows[0].textContent, /board-ui/, 'the row still names the agent by name');

  assert.equal(statuses[1].querySelector('.card-work-state').textContent, 'Idle');
  assert.doesNotMatch(statuses[1].textContent, / on /, 'an idle agent is on nothing');

  assert.match(rows[2].textContent, /a-closed/, 'a closed agent stays attached to the card');
  assert.match(rows[4].textContent, /Write the tests/, 'a task row still reads as the task it is');
  assert.equal(statuses[4].querySelector('.card-work-state').textContent, 'Working',
    'work an agent attached names that agent, and the served status comes with it');
  assert.match(rows[5].textContent, /abcdef1/, 'an anonymous commit row says nothing about any agent');
});

test('a card whose work names no live agent shows no status lines at all', async t => {
  serve(cardRoutes(full({ work: [{ kind: 'task', target: '12' }, { kind: 'agent', target: 'a-gone' }] }), () => Response.json(message(2))));
  const { render } = mount(t, boardPage([]));
  await render();
  await until(() => main.querySelectorAll('.card-work li').length === 2);
  assert.equal(main.querySelectorAll('.card-work-status').length, 0);
});

// --- control is a message ---

test('each control posts its one fixed text through the conversation route and shows it in the thread', async t => {
  const sent = [];
  const calls = serve(cardRoutes(full(), (path, options) => {
    const body = JSON.parse(options.body);
    sent.push(body);
    return Response.json(message(2 + sent.length - 1, { text: body.text }));
  }));
  const { render } = mount(t, boardPage([]));
  await render();
  await until(() => texts().length === 1);

  assert.deepEqual(WORK_CONTROLS.map(c => c.text),
    ['Start work on this card', 'Pause the work on this card', 'Resume the work on this card']);
  for (const [index, { text }] of WORK_CONTROLS.entries()) {
    await click(control(text));
    await until(() => sent.length === index + 1);
  }

  assert.deepEqual(sent, [{ text: 'Start work on this card' }, { text: 'Pause the work on this card' }, { text: 'Resume the work on this card' }],
    'the contract text, verbatim, and nothing else');
  assert.deepEqual(posts(calls).map(c => c.path),
    Array(3).fill('/api/projects/p-1/board/cards/c-1/messages'), 'control never touches the card itself');
  assert.deepEqual(texts(), ['message 1', 'Start work on this card', 'Pause the work on this card', 'Resume the work on this card'],
    'the thread is the confirmation');
  assert.equal(main.querySelector('.card-controls [role=alert]'), null);
});

test('a failed control says so, keeps the thread, and lets the control be pressed again', async t => {
  let fail = true;
  const calls = serve(cardRoutes(full(), (path, options) => fail
    ? Response.json({ detail: 'the thread refused the write' }, { status: 503 })
    : Response.json(message(2, { text: JSON.parse(options.body).text }))));
  const { render } = mount(t, boardPage([]));
  await render();
  await until(() => texts().length === 1);

  await click(control('Start work on this card'));
  await until(() => main.querySelector('.card-controls [role=alert]'));
  assert.match(main.querySelector('.card-controls [role=alert]').textContent, /Could not send “Start work on this card”: the thread refused the write/);
  assert.deepEqual(texts(), ['message 1'], 'nothing is invented when the post fails');
  assert.equal(control('Start work on this card').disabled, false);

  fail = false;
  await click(control('Start work on this card'));
  await until(() => texts().length === 2);
  assert.equal(main.querySelector('.card-controls [role=alert]'), null, 'a later success clears the error');
  assert.deepEqual(texts(), ['message 1', 'Start work on this card']);
  assert.equal(posts(calls).length, 2);
});

test('controls are disabled while their post is in flight', async t => {
  let release;
  const gate = new Promise(resolve => { release = resolve; });
  const calls = serve(cardRoutes(full(), (path, options) => gate.then(() =>
    Response.json(message(2, { text: JSON.parse(options.body).text })))));
  const { render } = mount(t, boardPage([]));
  await render();
  await until(() => texts().length === 1);

  await click(control('Pause the work on this card'));
  await act(() => delay(20));
  assert.deepEqual(allControls().map(b => b.disabled), [true, true, true], 'one control in flight holds the rest');
  assert.equal(control('Pause the work on this card').getAttribute('aria-busy'), 'true');
  await click(control('Start work on this card'));
  await act(() => delay(20));
  assert.equal(posts(calls).length, 1, 'a second press while in flight sends nothing');

  await act(async () => { release(); await delay(20); });
  await until(() => texts().length === 2);
  assert.deepEqual(texts(), ['message 1', 'Pause the work on this card']);
  assert.deepEqual(allControls().map(b => b.disabled), [false, false, false]);
  assert.equal(control('Pause the work on this card').getAttribute('aria-busy'), null);
});
