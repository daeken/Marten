import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { JSDOM } from 'jsdom';
import { act, createElement } from 'react';
import { Api } from '../src/api';
import { BoardPage, trackCardMessageSeq } from '../src/App';
import { MESSAGE_LIMIT, canSend, mergeMessages, messageBytes, olderAfter } from '../src/CardThread';

const dom = new JSDOM('<!doctype html><main></main>', { url: 'http://localhost/' });
globalThis.window = dom.window;
globalThis.document = dom.window.document;
globalThis.IS_REACT_ACT_ENVIRONMENT = true;
const { createRoot } = await import('react-dom/client');
const main = document.querySelector('main');

const project = { id: 'p-1', name: 'Marten', created: '2026-12-01T00:00:00Z', bindings: [], worktreesByDefault: false, paused: false, spentToday: 0 };
const columns = [{ id: 'col-backlog', title: 'Backlog' }, { id: 'col-done', title: 'Completed' }];
const summary = (overrides = {}) => ({
  id: 'c-1', columnId: 'col-backlog', position: 1024, title: 'Add XFS support', priority: 1, labels: [],
  acceptance: { total: 0, met: 0 }, archived: false, updatedAt: '2026-12-06T10:00:00Z',
  progress: null, blockingDecisions: 0, dependencies: [], parentId: null, ...overrides,
});
const full = (overrides = {}) => ({ ...summary(), description: 'Some text', acceptance: [], evidence: [], decisions: [], work: [], links: [], history: [], ...overrides });
const message = (seq, overrides = {}) => ({
  seq, at: `2026-12-10T10:${String(seq).padStart(2, '0')}:00Z`, role: 'sera', author: 'Sera', text: `message ${seq}`, ...overrides,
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

function setValue(element, value) {
  Object.getOwnPropertyDescriptor(dom.window.HTMLTextAreaElement.prototype, 'value').set.call(element, value);
  element.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
}

const click = element => act(() => element.click());
const button = text => [...main.querySelectorAll('button')].find(b => b.textContent.trim() === text);
const texts = () => [...main.querySelectorAll('.card-msg-text')].map(el => el.textContent);

function serve(handler) {
  const calls = [];
  globalThis.fetch = async (path, options = {}) => {
    calls.push({ path, options, body: options.body ? JSON.parse(options.body) : undefined });
    return handler(path, options);
  };
  return calls;
}

const quiet = path => /^\/api\/projects\/p-1\/board(\?|$)/.test(path);

// --- the pane's own rules ---

test('merges pages by seq in order, never duplicating a message', () => {
  const first = [message(3), message(1)];
  const second = [message(2), message(3, { text: 'edited 3' }), message(1)];
  const merged = mergeMessages(first, second);
  assert.deepEqual(merged.map(m => m.seq), [1, 2, 3]);
  assert.equal(merged[2].text, 'edited 3', 'the later copy wins');
  assert.deepEqual(merged, mergeMessages(merged, []), 'an empty page changes nothing');
});

test('an older page is the window just before the oldest message held', () => {
  assert.equal(olderAfter(201), 0);
  assert.equal(olderAfter(951), 750);
  assert.equal(olderAfter(51), 0, 'short threads ask from the start');
  assert.equal(olderAfter(500, 50), 449);
});

test('the composer refuses empty and over-long drafts and counts UTF-8 bytes', () => {
  assert.equal(messageBytes('caf\u00e9'), 5);
  assert.equal(canSend(''), false);
  assert.equal(canSend('   \n '), false);
  assert.equal(canSend('x'.repeat(MESSAGE_LIMIT)), true);
  assert.equal(canSend('x'.repeat(MESSAGE_LIMIT + 1)), false);
  assert.equal(canSend('\u00e9'.repeat(MESSAGE_LIMIT / 2)), true);
  assert.equal(canSend('\u00e9'.repeat(MESSAGE_LIMIT / 2 + 1)), false, 'two-byte characters count twice');
  assert.equal(canSend('x'.repeat(MESSAGE_LIMIT) + '   '), true, 'trailing space is trimmed first');
  assert.equal(canSend('hello', true), false, 'a send in flight is disabled');
});

test('the newest seq per card only moves forwards', () => {
  let seqs = {};
  seqs = trackCardMessageSeq(seqs, { projectId: 'p-1', cardId: 'c-1', seq: 4 });
  assert.deepEqual(seqs, { 'p-1:c-1': 4 });
  assert.equal(trackCardMessageSeq(seqs, { projectId: 'p-1', cardId: 'c-1', seq: 2 }), seqs, 'an old event changes nothing');
  seqs = trackCardMessageSeq(seqs, { projectId: 'p-1', cardId: 'c-1', seq: 5 });
  seqs = trackCardMessageSeq(seqs, { projectId: 'p-2', cardId: 'c-1', seq: 1 });
  assert.deepEqual(seqs, { 'p-1:c-1': 5, 'p-2:c-1': 1 });
});

// --- the pane in a card detail ---

test('the card conversation opens on the newest page, sends, and follows its own events only', async t => {
  const posts = [];
  const calls = serve((path, options) => {
    if (quiet(path)) return Response.json({ version: 2, columns, cards: [summary()] });
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'GET') return Response.json(full());
    if (path.startsWith('/api/projects/p-1/board/cards/c-1/messages')) {
      // A seq-only body is not the message; merging it would show a blank bubble and skip the read.
      if (options.method === 'POST') { posts.push(JSON.parse(options.body)); return Response.json({ seq: 9 }); }
      const after = new URLSearchParams(path.split('?')[1] ?? '').get('after');
      if (after === null) return Response.json({ messages: [message(1)], lastSeq: 1 });
      if (after === '1') return Response.json({ messages: [message(2, { text: 'What about #4?' })], lastSeq: 2 });
      if (after === '2') return Response.json({ messages: [message(3, { role: 'agent', author: 'Orchestrator (orch-1)', text: 'Done, see #4.' })], lastSeq: 3 });
      return Response.json({ messages: [], lastSeq: 3 });
    }
    throw new Error(`unexpected request ${path}`);
  });

  const api = new Api('t');
  const page = seqs => createElement(BoardPage, {
    api, project, cardId: 'c-1', version: 2, agents: [], messageSeqs: seqs,
    onOpenCard: () => {}, onBack: () => {},
  });
  const { render } = mount(t, page({}));
  await render();
  await until(() => texts().length === 1);
  assert.deepEqual(texts(), ['message 1']);
  assert.match(main.querySelector('.card-msg-sera').textContent, /Sera/);
  const opened = calls.find(c => c.path.includes('/messages'));
  assert.equal(new URLSearchParams(opened.path.split('?')[1]).get('limit'), '50');
  assert.equal(opened.options.cache, 'no-store');

  // The composer keeps an over-long draft out of the route and says why.
  const composer = main.querySelector('textarea[aria-label="Message about this card"]');
  await act(() => setValue(composer, 'x'.repeat(MESSAGE_LIMIT + 1)));
  assert.equal(button('Send').disabled, true);
  assert.match(main.querySelector('.card-msg-count').textContent, /too long/);
  await act(() => setValue(composer, 'What about #4?'));
  assert.equal(button('Send').disabled, false);

  await click(button('Send'));
  await until(() => posts.length === 1 && texts().length === 2);
  assert.deepEqual(posts, [{ text: 'What about #4?' }]);
  assert.equal(composer.value, '', 'the draft clears only after the message lands');
  assert.deepEqual(texts(), ['message 1', 'What about #4?']);

  // A live message for this card: the event carries only its seq, so the pane reads the window.
  await render(page({ 'p-1:c-1': 3 }));
  await until(() => texts().length === 3);
  assert.deepEqual(texts(), ['message 1', 'What about #4?', 'Done, see #4.']);
  assert.match(main.querySelectorAll('.card-msg')[2].textContent, /Orchestrator \(orch-1\)/);
  assert.ok(main.querySelectorAll('.card-msg')[2].classList.contains('card-msg-agent'));

  // Another card's event must not touch this pane.
  const before = calls.length;
  await render(page({ 'p-1:c-1': 3, 'p-1:c-2': 9 }));
  await act(() => delay(60));
  assert.equal(calls.length, before, 'no request for another card');
  assert.deepEqual(texts(), ['message 1', 'What about #4?', 'Done, see #4.']);
});

test('loading older pages walks back from the oldest message held', async t => {
  const older = Array.from({ length: 50 }, (_, i) => message(i + 51));
  const first = Array.from({ length: 50 }, (_, i) => message(i + 1));
  const calls = serve((path, options) => {
    if (quiet(path)) return Response.json({ version: 2, columns, cards: [summary()] });
    if (path === '/api/projects/p-1/board/cards/c-1' && options.method === 'GET') return Response.json(full());
    if (path.startsWith('/api/projects/p-1/board/cards/c-1/messages')) {
      const query = new URLSearchParams(path.split('?')[1] ?? '');
      if (query.has('after')) assert.equal(query.get('limit'), '200', 'older pages ask for the server maximum');
      return query.get('after') === '0'
        ? Response.json({ messages: first, lastSeq: 50 })
        : Response.json({ messages: older, lastSeq: 100 });
    }
    throw new Error(`unexpected request ${path}`);
  });

  const { render } = mount(t, createElement(BoardPage, {
    api: new Api('t'), project, cardId: 'c-1', version: 2, agents: [], messageSeqs: {},
    onOpenCard: () => {}, onBack: () => {},
  }));
  await render();
  await until(() => texts().length === 50);
  assert.equal(texts()[0], 'message 51');
  await until(() => button('Load older messages'));

  await click(button('Load older messages'));
  await until(() => texts().length === 100);
  const olderCall = calls.find(c => c.path.includes('after=0'));
  assert.ok(olderCall, 'the oldest cursor asks from the start of the thread');
  assert.deepEqual(texts().slice(0, 3), ['message 1', 'message 2', 'message 3']);
  assert.equal(texts().at(-1), 'message 100');
  await until(() => !button('Load older messages'));
  assert.match(main.textContent, /Conversation\s*100/, 'the badge counts what is loaded');
});
