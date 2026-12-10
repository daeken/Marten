import assert from 'node:assert/strict';
import { setTimeout as delay } from 'node:timers/promises';
import { test } from 'node:test';
import { JSDOM } from 'jsdom';
import { act, createElement, useState } from 'react';
import { Api } from '../src/api';
import { App } from '../src/App';
import { DecisionInbox } from '../src/DecisionInbox';
import { withoutDecision } from '../src/decisions';

const dom = new JSDOM('<!doctype html><main></main>', { url: 'http://localhost/' });
globalThis.window = dom.window;
globalThis.document = dom.window.document;
globalThis.localStorage = dom.window.localStorage;
globalThis.location = dom.window.location;
globalThis.history = dom.window.history;
globalThis.IS_REACT_ACT_ENVIRONMENT = true;
const { createRoot } = await import('react-dom/client');
const main = document.querySelector('main');

/** One open decision as the inbox route serves it. */
const decision = (overrides = {}) => ({
  projectId: 'p-1', projectName: 'Marten', projectLabels: ['repo'],
  cardId: 'c-1', cardTitle: 'Add XFS support', columnId: 'col-doing',
  decisionId: 'd-1', question: 'Which filesystem layout?', context: 'The installer needs one.',
  options: [{ label: 'flat', description: 'one root' }, { label: 'nested', description: 'root subvolume' }],
  recommendation: 'flat', blocking: true, at: '2026-12-06T09:00:00Z',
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
  Object.getOwnPropertyDescriptor(dom.window.HTMLInputElement.prototype, 'value').set.call(element, value);
  element.dispatchEvent(new dom.window.Event('input', { bubbles: true }));
}

const click = element => act(() => element.click());
const rows = () => [...main.querySelectorAll('.inbox-decision')];
const button = (text, scope = main) => [...scope.querySelectorAll('button')].find(b => b.textContent.trim() === text);
/** An option button holds its label, an optional recommended tag and a description, so match the label. */
const option = (label, scope = main) => [...scope.querySelectorAll('.decision-choice')].find(b => b.querySelector('.decision-choice-label')?.textContent === label);
/** A sidebar nav row by its name, whatever badges sit beside it. */
const navRow = (name, scope = main) => [...scope.querySelectorAll('button.agent')].find(b => b.querySelector('.name')?.textContent === name);

/** The inbox with the shell's job done for it: answering a decision removes its row. */
function Harness({ api, initial, onOpen }) {
  const [items, setItems] = useState(initial);
  return createElement(DecisionInbox, {
    api, items, onOpenCard: onOpen,
    onAnswered: answered => setItems(current => current && withoutDecision(current, answered)),
  });
}

test('decisions render in the order served, with their project, card, options and recommendation', async t => {
  const blocking = decision();
  const older = decision({ projectId: 'p-2', projectName: 'Digest', cardId: 'c-9', cardTitle: 'Pick an author', columnId: 'col-backlog',
    decisionId: 'd-4', question: 'Who writes the intro?', context: null, blocking: false, at: '2026-12-04T09:00:00Z',
    options: [{ label: 'Sera', description: 'her voice' }], recommendation: 'Let Sera decide in context' });
  const api = { answerDecision: async () => { throw new Error('not answering here'); } };
  const opened = [];
  const { render } = mount(t, createElement(Harness, { api, initial: [blocking, older], onOpen: (p, c) => opened.push([p, c]) }));
  await render();

  assert.equal(rows().length, 2, 'both open decisions are listed');
  assert.deepEqual(rows().map(row => row.getAttribute('aria-label')), ['Which filesystem layout?', 'Who writes the intro?'],
    'the served order is kept: blocking first, then oldest');
  assert.deepEqual(rows().map(row => row.querySelector('.inbox-decision-head .tag').textContent), ['Marten', 'Digest']);

  const first = rows()[0];
  assert.ok(first.classList.contains('blocking'));
  assert.match(first.textContent, /Add XFS support/, 'the card is named');
  assert.match(first.textContent, /The installer needs one\./, 'context reads');
  assert.deepEqual([...first.querySelectorAll('.decision-choice-label')].map(e => e.textContent), ['flat', 'nested']);
  assert.equal(first.querySelectorAll('.tag.recommended').length, 1, 'one option is marked');
  assert.equal(first.querySelector('.decision-choice .tag.recommended').closest('button').textContent.startsWith('flat'), true,
    'the recommendation marks the option it names');
  assert.equal(rows()[1].querySelectorAll('.tag.recommended').length, 0, 'a recommendation that names no option marks none');
  assert.match(rows()[1].textContent, /Recommended: Let Sera decide in context/);

  await click(button('Add XFS support', first));
  assert.deepEqual(opened, [['p-1', 'c-1']], 'the card opens from the inbox');
});

test('answering sends the chosen index and the words, then drops the row and shows what was recorded', async t => {
  const calls = [];
  const api = {
    answerDecision: async (projectId, cardId, decisionId, answer) => {
      calls.push({ projectId, cardId, decisionId, answer });
      return { decisions: [{ id: decisionId, state: 'answered', answer: 'nested — root subvolume, ship it' }] };
    },
  };
  const second = decision({ cardId: 'c-2', cardTitle: 'Other', decisionId: 'd-2', question: 'Who writes the intro?', blocking: false });
  const { render } = mount(t, createElement(Harness, { api, initial: [decision(), second] }));
  await render();

  const first = rows()[0];
  assert.equal(button('Answer', first).disabled, true, 'an empty answer cannot send');
  await click(option('nested', first));
  assert.equal(option('nested', first).getAttribute('aria-pressed'), 'true');
  assert.equal(button('Answer', first).disabled, false, 'a chosen option can send on its own');

  setValue(first.querySelector('input'), '  ship it  ');
  await click(button('Answer', first));
  await until(() => calls.length === 1);
  assert.deepEqual(calls[0], { projectId: 'p-1', cardId: 'c-1', decisionId: 'd-1', answer: { choice: 1, text: 'ship it' } });

  await until(() => rows().length === 1);
  assert.equal(rows()[0].getAttribute('aria-label'), 'Who writes the intro?', 'only the answered row leaves');
  const confirmed = main.querySelector('[role=status]');
  assert.ok(confirmed, 'the recorded answer is shown');
  assert.match(confirmed.textContent, /Answered: nested — root subvolume, ship it/);
});

test('an answer that fails keeps the row, its choice and an error line', async t => {
  const api = { answerDecision: async () => { throw new Error('The board is busy; try again.'); } };
  const { render } = mount(t, createElement(Harness, { api, initial: [decision()] }));
  await render();

  const row = rows()[0];
  await click(option('flat', row));
  setValue(row.querySelector('input'), 'go with the simple one');
  await click(button('Answer', row));

  await until(() => main.querySelector('[role=alert]'));
  assert.equal(rows().length, 1, 'the question stays');
  assert.match(main.querySelector('[role=alert]').textContent, /The board is busy; try again\./);
  assert.equal(option('flat').getAttribute('aria-pressed'), 'true', 'the chosen option survives the failure');
  assert.equal(main.querySelector('[role=status]'), null, 'nothing is confirmed');
});

test('an empty inbox says so instead of looking broken', async t => {
  const api = { answerDecision: async () => undefined };
  const { render } = mount(t, createElement(DecisionInbox, { api, items: [], onAnswered: () => {} }));
  await render();
  assert.equal(rows().length, 0);
  assert.match(main.textContent, /Nothing is waiting on your decision\./);
});

test('the shell counts open decisions, drops a row on decision-answered and empties on the last one', async t => {
  dom.window.localStorage.setItem('marten.token', 't');
  const status = {
    auth: { connected: false, signingIn: false }, backends: [], config: {},
    agents: [], projects: [{ id: 'p-1', name: 'Marten', created: '2026-12-01T00:00:00Z', bindings: [], worktreesByDefault: false, paused: false, spentToday: 0 }],
    inbox: 0, openQuestions: 0, paused: false,
  };
  let decisions = [decision(), decision({ cardId: 'c-2', cardTitle: 'Other', decisionId: 'd-2', question: 'Who writes the intro?', blocking: false })];
  const prior = globalThis.fetch;
  globalThis.fetch = async (path, options = {}) => {
    if (path === '/api/status') return Response.json(status);
    if (path === '/api/decisions') return Response.json(decisions);
    if (path === '/api/overview') return Response.json({ projects: [], blockingDecisions: 0, agentsWorking: 0 });
    if (path === '/api/inbox') return Response.json([]);
    if (path === '/api/pair/devices') return Response.json({ enabled: false, requiresTailscaleEnrollment: false, devices: [] });
    return Response.json({});
  };
  const handlers = [];
  const realEvents = Api.prototype.events;
  Api.prototype.events = function (onEvent) { handlers.push(onEvent); return () => {}; };
  t.after(() => { Api.prototype.events = realEvents; globalThis.fetch = prior; });

  const { render } = mount(t, createElement(App));
  await render();
  await until(() => /2 decisions/.test(main.querySelector('.sidebar')?.textContent ?? ''));
  const sidebar = main.querySelector('.sidebar');
  assert.equal(sidebar.querySelector('.badge.decisions').getAttribute('title'), '2 open decisions waiting for you, 1 blocking');

  await click(navRow('Inbox', sidebar));
  await until(() => rows().length === 2);
  assert.match(main.textContent, /Waiting on your decision/);

  await act(() => handlers.forEach(handle => handle({ type: 'decision-answered', projectId: 'p-1', cardId: 'c-1', decisionId: 'd-1' })));
  await until(() => rows().length === 1);
  assert.equal(rows()[0].getAttribute('aria-label'), 'Who writes the intro?');
  assert.match(sidebar.querySelector('.badge.decisions').textContent, /1 decision/);

  await act(() => handlers.forEach(handle => handle({ type: 'decision-answered', projectId: 'p-1', cardId: 'c-2', decisionId: 'd-2' })));
  await until(() => rows().length === 0);
  assert.equal(sidebar.querySelector('.badge.decisions'), null, 'no count with nothing open');
  assert.match(main.textContent, /Nothing is waiting on you\./);
});