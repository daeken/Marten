import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { JSDOM } from 'jsdom';
import { act, createElement } from 'react';
import { Api } from '../src/api';
import { Board } from '../src/Board';
import { CardDetail } from '../src/CardDetail';

const dom = new JSDOM('<!doctype html><main></main>', { url: 'http://localhost/' });
globalThis.window = dom.window;
globalThis.document = dom.window.document;
globalThis.IS_REACT_ACT_ENVIRONMENT = true;
const { createRoot } = await import('react-dom/client');
const main = document.querySelector('main');

const project = { id: 'p-1', name: 'Marten', created: '2026-12-01T00:00:00Z', bindings: [], worktreesByDefault: false, paused: false, spentToday: 0 };
const columns = [{ id: 'col-backlog', title: 'Backlog' }, { id: 'col-done', title: 'Completed' }];
const summary = (overrides = {}) => ({
  id: 'c-1', columnId: 'col-backlog', position: 1024, title: 'Add XFS support', priority: 1, labels: ['fs'],
  acceptance: { total: 2, met: 1 }, archived: false, updatedAt: '2026-12-06T10:00:00Z',
  progress: 'AArch64 boots; userspace ELF loading outstanding.', blockingDecisions: 1, dependencies: ['c-2'],
  parentId: null, ...overrides,
});
const full = (overrides = {}) => ({
  ...summary(), description: 'Some **bold** text', spec: '## Spec',
  acceptance: [{ id: 'ac-1', text: 'mkfs.xfs image mounts', state: 'met' }, { id: 'ac-2', text: 'root mounts', state: 'pending' }],
  evidence: [{ id: 'ev-1', kind: 'commit', target: 'abc1234', summary: 'first cut', at: '2026-12-06T09:00:00Z', by: 'task-1' }],
  decisions: [{ id: 'd-1', question: 'Which filesystem layout?', options: [{ label: 'flat', description: 'one root' }], blocking: true, state: 'open', at: '2026-12-06T09:00:00Z' }],
  work: [{ agentId: 'task-1', task: '#3', note: 'mount work', at: '2026-12-06T09:00:00Z' }],
  links: [{ kind: 'url', target: 'https://example.test/design', title: 'design note' }],
  history: [{ at: '2026-12-06T10:00:00Z', actor: 'Sera', action: 'card.update', summary: 'Sera updated the card', version: 4 }],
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

function setValue(element, value) {
  const proto = element instanceof dom.window.HTMLTextAreaElement ? dom.window.HTMLTextAreaElement.prototype : dom.window.HTMLInputElement.prototype;
  Object.getOwnPropertyDescriptor(proto, 'value').set.call(element, value);
  element.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
}

const click = element => act(() => element.click());
const button = text => [...main.querySelectorAll('button')].find(b => b.textContent.trim() === text);

function serve(handler) {
  const calls = [];
  globalThis.fetch = async (path, options = {}) => {
    calls.push({ path, options, body: options.body ? JSON.parse(options.body) : undefined });
    return handler(path, options, calls.length);
  };
  return calls;
}

const boardRead = path => /^\/api\/projects\/p-1\/board(\?|$)/.test(path);

test('board renders columns, card badges and the empty invitation, and adds a card inline', async t => {
  let cards = [summary()];
  const calls = serve(path => {
    if (boardRead(path)) return Response.json({ version: 2, columns, cards });
    if (path === '/api/projects/p-1/board/cards') {
      cards = [...cards, { ...summary({ id: 'c-3', title: 'New card', position: 2048, acceptance: { total: 0, met: 0 }, blockingDecisions: 0, dependencies: [], progress: null, labels: [] }) }];
      return Response.json(full({ id: 'c-3', title: 'New card', position: 2048, acceptance: [], decisions: [], dependencies: [], progress: null, labels: [] }), { status: 201 });
    }
    throw new Error(`unexpected request ${path}`);
  });
  const opened = [];
  const { render } = mount(t, createElement(Board, { api: new Api('t'), project, version: 0, onOpenCard: id => opened.push(id) }));
  await render();
  await until(() => main.querySelector('.bcard'));
  assert.match(main.textContent, /Marten board/);
  assert.match(main.textContent, /✓ 1\/2/);
  assert.match(main.textContent, /⚑ 1/);
  assert.match(main.textContent, /⇢ 1/);
  assert.match(main.textContent, /P1/);
  assert.match(main.textContent, /AArch64 boots/);
  assert.match(main.textContent, /fs/);
  assert.equal(main.querySelectorAll('.board-col').length, 2);

  await click(main.querySelector('.bcard'));
  assert.deepEqual(opened, ['c-1']);

  const composer = main.querySelector('input[aria-label="Add card to Backlog"]');
  await act(() => setValue(composer, 'New card'));
  await act(() => composer.form.dispatchEvent(new dom.window.Event('submit', { bubbles: true, cancelable: true })));
  await until(() => main.textContent.includes('New card') && calls.some(c => c.path === '/api/projects/p-1/board/cards'));
  const created = calls.find(c => c.path === '/api/projects/p-1/board/cards');
  assert.equal(created.options.method, 'POST');
  assert.deepEqual(created.body, { title: 'New card', columnId: 'col-backlog' });
  assert.equal(main.querySelectorAll('.bcard').length, 2);
});

test('the card menu moves a card with the sparse position the move route takes', async t => {
  const calls = serve(path => {
    if (boardRead(path)) return Response.json({ version: 2, columns, cards: [summary(), summary({ id: 'c-2', title: 'Boot userspace', position: 2048 })] });
    if (path === '/api/projects/p-1/board/cards/c-1/move') return Response.json(full({ columnId: 'col-done', position: 1024 }));
    throw new Error(`unexpected request ${path}`);
  });
  const { render } = mount(t, createElement(Board, { api: new Api('t'), project, version: 0, onOpenCard: () => {} }));
  await render();
  await until(() => main.querySelectorAll('.bcard').length === 2);
  await click(main.querySelector('[aria-label="Card menu for Add XFS support"]'));
  await until(() => main.querySelector('.bcard-menu'));
  await click(button('→ Move right'));
  await until(() => calls.some(c => c.path.endsWith('/cards/c-1/move')));
  const move = calls.find(c => c.path.endsWith('/cards/c-1/move'));
  assert.equal(move.options.method, 'POST');
  assert.deepEqual(move.body, { columnId: 'col-done', position: 1024 });
  await until(() => [...main.querySelectorAll('.board-col')][1].textContent.includes('Add XFS support'));
});

test('deleting a column with cards asks where they should go and keeps archived cards', async t => {
  const cards = [summary(), summary({ id: 'c-2', title: 'Boot userspace', position: 2048 })];
  const old = summary({ id: 'c-9', columnId: 'col-done', title: 'Old work', position: 1024, archived: true });
  const calls = serve(path => {
    if (path === '/api/projects/p-1/board/columns/col-backlog?includeArchived=true') {
      return Response.json({ version: 3, columns: [columns[1]], cards: [old, ...cards.map(c => ({ ...c, columnId: 'col-done' }))] });
    }
    if (boardRead(path)) return Response.json({ version: 2, columns, cards: path.includes('includeArchived=true') ? [old, ...cards] : cards });
    throw new Error(`unexpected request ${path}`);
  });
  const { render } = mount(t, createElement(Board, { api: new Api('t'), project, version: 0, onOpenCard: () => {} }));
  await render();
  await until(() => main.querySelectorAll('.bcard').length === 2);
  await click(main.querySelector('input[type="checkbox"]'));
  await until(() => main.textContent.includes('Old work'));
  assert.ok(calls.some(c => boardRead(c.path) && c.path.includes('includeArchived=true')), 'the toggle refetches with archived cards');

  await click(main.querySelector('[aria-label="Delete Backlog"]'));
  await until(() => main.querySelector('.board-col-confirm'));
  assert.match(main.querySelector('.board-col-confirm').textContent, /holds 2 cards/);
  assert.ok(main.querySelector('.board-col-confirm select'));
  assert.equal(button('Delete column').disabled, true, 'a target is required while cards remain');
  await act(() => {
    const select = main.querySelector('.board-col-confirm select');
    Object.getOwnPropertyDescriptor(dom.window.HTMLSelectElement.prototype, 'value').set.call(select, 'col-done');
    select.dispatchEvent(new dom.window.Event('change', { bubbles: true }));
  });
  assert.equal(button('Delete column').disabled, false);
  assert.equal(calls.filter(c => c.options.method === 'DELETE').length, 0);

  await click(button('Delete column'));
  await until(() => calls.some(c => c.options.method === 'DELETE'));
  const remove = calls.find(c => c.options.method === 'DELETE');
  assert.equal(remove.path, '/api/projects/p-1/board/columns/col-backlog?includeArchived=true');
  assert.deepEqual(remove.body, { targetColumnId: 'col-done' });
  await until(() => main.querySelectorAll('.board-col').length === 1);
  assert.match(main.textContent, /Old work/, 'the archived card survives the column mutation');
  assert.equal(main.querySelectorAll('.bcard').length, 3);
});

test('card detail renders markdown, saves with the loaded updatedAt and surfaces a 409', async t => {
  let patched = null;
  let reads = 0;
  const calls = serve((path, options) => {
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'GET') {
      reads++;
      return Response.json(full({ updatedAt: reads > 1 ? '2026-12-06T11:00:00Z' : '2026-12-06T10:00:00Z' }));
    }
    if (boardRead(path)) return Response.json({ version: 2, columns, cards: [summary()] });
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'PATCH') {
      patched = calls.at(-1).body;
      return new Response(JSON.stringify({ error: 'board-version', version: 7 }), { status: 409, headers: { 'Content-Type': 'application/json' } });
    }
    throw new Error(`unexpected request ${path}`);
  });
  const { render } = mount(t, createElement(CardDetail, { api: new Api('t'), project, cardId: 'c-1', version: 0, agents: [], onBack: () => {} }));
  await render();
  await until(() => main.querySelector('.card-detail h2'));
  assert.match(main.querySelector('.card-detail h2').textContent, /Add XFS support/);
  assert.match(main.textContent, /Backlog/);
  assert.ok(main.querySelector('.md strong'), 'description renders as markdown');
  assert.match(main.textContent, /mkfs\.xfs image mounts/);
  assert.match(main.textContent, /Which filesystem layout\?/);
  assert.match(main.textContent, /design note/);
  assert.match(main.textContent, /Sera updated the card/);
  assert.match(main.textContent, /Task 3/, 'a phase 1 work item still reads');
  assert.equal(main.querySelector('.card-work .card-work-detach'), null,
    'a phase 1 row carries no kind or target the board could match, so it offers no detach');

  await click(button('Edit'));
  await until(() => main.querySelector('textarea[aria-label="Description"]'));
  await act(() => setValue(main.querySelector('textarea[aria-label="Description"]'), 'Changed description'));
  await click(button('Save'));
  await until(() => main.textContent.includes('Someone changed this card'));
  assert.equal(patched.description, 'Changed description');
  assert.equal(patched.expectedUpdatedAt, '2026-12-06T10:00:00Z');
  await until(() => reads > 1);
  assert.match(main.textContent, /newer version has been loaded/);
});

test('work items read by kind, detach with their target, and mechanical evidence is marked', async t => {
  let card = full({
    evidence: [
      { id: 'ev-1', kind: 'commit', target: 'abcdef1234567890', summary: 'first cut', at: '2026-12-06T09:00:00Z', by: 'task-1' },
      { id: 'ev-2', kind: 'test', target: 'npm test', summary: 'board-ui task #4 passed', at: '2026-12-06T09:30:00Z', by: 'marten', automatic: true },
      { id: 'ev-3', kind: 'test', target: 'npm test -- --grep mounts', summary: 'ran it by hand', at: '2026-12-06T09:45:00Z', by: 'Sera' },
    ],
    work: [
      { kind: 'task', target: '12', title: 'mount work', at: '2026-12-06T09:00:00Z' },
      { kind: 'agent', target: 'task-1', at: '2026-12-06T09:00:00Z' },
      { kind: 'commit', target: 'abcdef1234567890', at: '2026-12-06T09:00:00Z' },
      { kind: 'pr', target: '85', at: '2026-12-06T09:00:00Z' },
      { kind: 'url', target: 'https://github.com/daeken/Marten/pull/85', at: '2026-12-06T09:00:00Z' },
      { kind: 'session', target: 'ses-42', at: '2026-12-06T09:00:00Z' },
    ],
  });
  const calls = serve((path, options) => {
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'GET') return Response.json(card);
    if (path === '/api/projects/p-1/board/cards/c-1/work') {
      const body = calls.at(-1).body;
      card = body.detach
        ? full({ work: card.work.filter(w => !(w.kind === body.kind && w.target === body.target)) })
        : full({ work: [...card.work, { kind: body.kind, target: body.target, title: body.title, at: '2026-12-06T10:30:00Z' }] });
      return Response.json(card);
    }
    if (boardRead(path)) return Response.json({ version: 2, columns, cards: [summary()] });
    throw new Error(`unexpected request ${path}`);
  });
  const agents = [{ id: 'task-1', name: 'board-ui', kind: 'task', created: '', workingDirectory: '', status: 'idle', pending: 0, abandonedRunspaces: [] }];
  const { render } = mount(t, createElement(CardDetail, { api: new Api('t'), project, cardId: 'c-1', version: 0, agents, onBack: () => {} }));
  await render();
  await until(() => main.querySelectorAll('.card-work li').length === 6);

  const rows = () => [...main.querySelectorAll('.card-work li')];
  assert.deepEqual(rows().map(li => li.querySelector('.tag').textContent), ['task', 'agent', 'commit', 'pr', 'url', 'session']);
  assert.deepEqual(rows().map(li => li.querySelector('.card-work-target').textContent),
    ['Task 12', 'board-ui', 'abcdef1', 'PR #85', 'github.com/daeken/Marten/pull/85', 'Session ses-42']);
  assert.match(rows()[0].textContent, /mount work/);

  // Only the item the server flagged carries the marker, and it says what it means.
  const evidence = [...main.querySelectorAll('.card-evidence li')];
  const marked = evidence.filter(li => li.querySelector('.tag.auto'));
  assert.equal(marked.length, 1);
  assert.match(marked[0].textContent, /test\s*automatic\s*npm test\s*board-ui task #4 passed/);
  assert.match(marked[0].querySelector('.tag.auto').getAttribute('title'), /completion check/);
  assert.equal(evidence[0].querySelector('.tag.auto'), null, 'a hand-added commit is not marked');
  assert.equal(evidence[2].querySelector('.tag.auto'), null, 'a test-kind item added by hand is not marked either');

  // The kind selector drives the same attach form, and the agent datalist is still there.
  const select = main.querySelector('select[aria-label="Work kind"]');
  assert.equal(select.value, 'task');
  assert.ok(main.querySelector('datalist#card-detail-agents option[value="task-1"]'));
  await act(() => {
    Object.getOwnPropertyDescriptor(dom.window.HTMLSelectElement.prototype, 'value').set.call(select, 'agent');
    select.dispatchEvent(new dom.window.Event('change', { bubbles: true }));
  });
  await act(() => setValue(main.querySelector('input[aria-label="Work target"]'), 'task-1'));
  await click(button('Attach work'));
  await until(() => calls.some(c => c.path.endsWith('/cards/c-1/work')));
  assert.deepEqual(calls.find(c => c.path.endsWith('/cards/c-1/work')).body, { kind: 'agent', target: 'task-1', title: null });
  await until(() => rows().length === 7);

  await click(main.querySelector('[aria-label="Detach abcdef1"]'));
  await until(() => calls.filter(c => c.path.endsWith('/cards/c-1/work')).length === 2);
  const detach = calls.filter(c => c.path.endsWith('/cards/c-1/work'))[1];
  assert.equal(detach.options.method, 'POST');
  assert.deepEqual(detach.body, { kind: 'commit', target: 'abcdef1234567890', detach: true });
  await until(() => !rows().some(li => li.textContent.includes('abcdef1')));
  assert.equal(rows().length, 6, 'only the matching item is removed');

});

test('answering a decision sends the option index and shows the recorded answer', async t => {
  const open = full();
  const answered = full({
    decisions: [{ ...open.decisions[0], state: 'answered', answer: 'flat — one root' }],
  });
  let card = open;
  const calls = serve((path, options) => {
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'GET') return Response.json(card);
    if (path === '/api/projects/p-1/board/cards/c-1/decisions/d-1/answer') {
      card = answered;
      return Response.json(answered);
    }
    if (boardRead(path)) return Response.json({ version: 2, columns, cards: [summary()] });
    throw new Error(`unexpected request ${path}`);
  });
  const { render } = mount(t, createElement(CardDetail, { api: new Api('t'), project, cardId: 'c-1', version: 0, agents: [], onBack: () => {} }));
  await render();
  await until(() => main.querySelector('.card-decision input[type="radio"]'));
  await click(main.querySelector('.card-decision input[type="radio"]'));
  await act(() => setValue(main.querySelector('input[aria-label="Answer for: Which filesystem layout?"]'), 'one root'));
  await click(button('Answer'));
  await until(() => calls.some(c => c.path.endsWith('/decisions/d-1/answer')));
  const answer = calls.find(c => c.path.endsWith('/decisions/d-1/answer'));
  assert.equal(answer.options.method, 'POST');
  assert.deepEqual(answer.body, { choice: 0, text: 'one root' });
  await until(() => main.querySelector('.card-decision.answered'));
  assert.match(main.querySelector('.card-decision.answered').textContent, /flat — one root/);
});
