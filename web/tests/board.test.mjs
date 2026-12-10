import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Api, ApiError, isConflict } from '../src/api';
import { dropIndexFor, matchesQuery, moveCardLocally, moveTarget, orderedCards, positionBetween, summarizeCard } from '../src/Board';

const api = new Api('fixture-token');
const json = (body, status = 200) => Response.json(body, { status });
const card = (overrides = {}) => ({
  id: 'c-1a2b3c4d', columnId: 'col-backlog', position: 1024, title: 'Add XFS support',
  acceptance: [{ id: 'ac-1', text: 'mounts', state: 'met' }], priority: 2, labels: ['fs'],
  archived: false, updatedAt: '2026-12-06T10:00:00Z', ...overrides,
});

async function call(response, invoke, check) {
  const prior = globalThis.fetch;
  const calls = [];
  globalThis.fetch = async (path, options = {}) => {
    calls.push({ path, options });
    return typeof response === 'function' ? response(path, options) : response;
  };
  try {
    const result = await invoke();
    check(calls[0], result);
    return result;
  } finally {
    globalThis.fetch = prior;
  }
}

const body = call0 => JSON.parse(call0.options.body);

const columns = [
  { id: 'col-backlog', title: 'Backlog' },
  { id: 'col-pending', title: 'Pending' },
  { id: 'col-done', title: 'Completed' },
];
const summary = (id, columnId, position, overrides = {}) => ({
  id, columnId, position, title: id.toUpperCase(), labels: [], acceptance: { total: 0, met: 0 },
  archived: false, priority: null, blockingDecisions: 0, dependencies: [], updatedAt: '2026-12-06T10:00:00Z', ...overrides,
});

// --- api client mapping ---

test('reads a board with no-store and builds the documented query', async () => {
  await call(json({ version: 3, columns, cards: [] }), () => api.board('p-1'), ({ path, options }, result) => {
    assert.equal(path, '/api/projects/p-1/board');
    assert.equal(options.method, 'GET');
    assert.equal(options.cache, 'no-store');
    assert.equal(options.headers.Authorization, 'Bearer fixture-token');
    assert.equal(result.version, 3);
  });
  await call(json({ version: 3, columns, cards: [] }), () => api.board('p-1', { includeArchived: true, column: 'col a', label: 'kernel' }), ({ path }) => {
    const query = new URLSearchParams(path.split('?')[1]);
    assert.equal(query.get('includeArchived'), 'true');
    assert.equal(query.get('column'), 'col a');
    assert.equal(query.get('label'), 'kernel');
  });
});

test('reads one card and its history page', async () => {
  await call(json({ ...card(), history: [] }), () => api.boardCard('p-1', 'c-1'), ({ path, options }) => {
    assert.equal(path, '/api/projects/p-1/board/cards/c-1');
    assert.equal(options.cache, 'no-store');
  });
  // The cursor is the integer seq the server pages on, not a timestamp.
  await call(json({ entries: [], hasOlder: false }), () => api.boardHistory('p-1', { card: 'c-1', limit: 50, before: 42 }), ({ path }) => {
    const query = new URLSearchParams(path.split('?')[1]);
    assert.equal(query.get('card'), 'c-1');
    assert.equal(query.get('limit'), '50');
    assert.equal(query.get('before'), '42');
  });
});

test('creates and patches cards with the expected timestamp', async () => {
  await call(json(card(), 201), () => api.createCard('p-1', { title: 'Add XFS support', columnId: 'col-backlog', labels: ['fs'] }), ({ path, options }) => {
    assert.equal(path, '/api/projects/p-1/board/cards');
    assert.equal(options.method, 'POST');
    assert.deepEqual(body({ options }), { title: 'Add XFS support', columnId: 'col-backlog', labels: ['fs'] });
  });
  await call(json(card()), () => api.updateCard('p-1', 'c-1', { title: 'New', description: null, expectedUpdatedAt: '2026-12-06T10:00:00Z' }), ({ path, options }) => {
    assert.equal(path, '/api/projects/p-1/board/cards/c-1');
    assert.equal(options.method, 'PATCH');
    assert.deepEqual(body({ options }), { title: 'New', description: null, expectedUpdatedAt: '2026-12-06T10:00:00Z' });
  });
});

test('moves, archives and records card activity on the documented routes', async () => {
  const cases = [
    [() => api.moveCard('p-1', 'c-1', { columnId: 'col-pending', position: 1536 }), 'POST', '/api/projects/p-1/board/cards/c-1/move', { columnId: 'col-pending', position: 1536 }],
    [() => api.archiveCard('p-1', 'c-1', true), 'POST', '/api/projects/p-1/board/cards/c-1/archive', { archived: true }],
    [() => api.addEvidence('p-1', 'c-1', { kind: 'commit', target: 'abc1234' }), 'POST', '/api/projects/p-1/board/cards/c-1/evidence', { kind: 'commit', target: 'abc1234' }],
    [() => api.attachWork('p-1', 'c-1', { kind: 'task', target: '12', title: 'mount work' }), 'POST', '/api/projects/p-1/board/cards/c-1/work', { kind: 'task', target: '12', title: 'mount work' }],
    // One route, one flag: detaching sends the item's kind and target back with `detach`.
    [() => api.detachWork('p-1', 'c-1', { kind: 'commit', target: 'abc1234' }), 'POST', '/api/projects/p-1/board/cards/c-1/work', { kind: 'commit', target: 'abc1234', detach: true }],
    [() => api.askDecision('p-1', 'c-1', { question: 'Which?', options: [{ label: 'A', description: 'first' }], blocking: true }), 'POST', '/api/projects/p-1/board/cards/c-1/decisions', { question: 'Which?', options: [{ label: 'A', description: 'first' }], blocking: true }],
    [() => api.answerDecision('p-1', 'c-1', 'd-1', { choice: 0, text: 'because' }), 'POST', '/api/projects/p-1/board/cards/c-1/decisions/d-1/answer', { choice: 0, text: 'because' }],
  ];
  for (const [invoke, method, path, expected] of cases) {
    await call(json(card()), invoke, (call0) => {
      assert.equal(call0.path, path);
      assert.equal(call0.options.method, method);
      assert.deepEqual(body(call0), expected);
    });
  }
});

test('manages columns, including a delete that needs a target', async () => {
  const board = { version: 4, columns, cards: [] };
  const cases = [
    [() => api.createColumn('p-1', { title: 'Review', position: 3 }), 'POST', '/api/projects/p-1/board/columns', { title: 'Review', position: 3 }],
    [() => api.updateColumn('p-1', 'col-review', { title: 'QA' }), 'PATCH', '/api/projects/p-1/board/columns/col-review', { title: 'QA' }],
    [() => api.moveColumn('p-1', 'col-review', 1), 'POST', '/api/projects/p-1/board/columns/col-review/move', { position: 1 }],
    [() => api.deleteColumn('p-1', 'col-review', 'col-done'), 'DELETE', '/api/projects/p-1/board/columns/col-review', { targetColumnId: 'col-done' }],
  ];
  for (const [invoke, method, path, expected] of cases) {
    await call(json(board), invoke, (call0) => {
      assert.equal(call0.path, path);
      assert.equal(call0.options.method, method);
      assert.deepEqual(body(call0), expected);
    });
  }
  await call(json(board), () => api.deleteColumn('p-1', 'col-review'), (call0) => assert.equal(call0.options.body, undefined));

  // A board that is showing archived cards asks every column mutation to keep them in the answer.
  const archived = [
    [() => api.createColumn('p-1', { title: 'Review', position: 3 }, true), 'POST', '/api/projects/p-1/board/columns?includeArchived=true', { title: 'Review', position: 3 }],
    [() => api.updateColumn('p-1', 'col-review', { title: 'QA' }, true), 'PATCH', '/api/projects/p-1/board/columns/col-review?includeArchived=true', { title: 'QA' }],
    [() => api.moveColumn('p-1', 'col-review', 1, true), 'POST', '/api/projects/p-1/board/columns/col-review/move?includeArchived=true', { position: 1 }],
    [() => api.deleteColumn('p-1', 'col-review', 'col-done', true), 'DELETE', '/api/projects/p-1/board/columns/col-review?includeArchived=true', { targetColumnId: 'col-done' }],
  ];
  for (const [invoke, method, path, expected] of archived) {
    await call(json(board), invoke, (call0) => {
      assert.equal(call0.path, path);
      assert.equal(call0.options.method, method);
      assert.deepEqual(body(call0), expected);
    });
  }
});

test('reads and appends card messages on the conversation route', async () => {
  const page = { messages: [{ seq: 1, at: '2026-12-10T10:00:00Z', role: 'sera', author: 'Sera', text: 'hi' }], lastSeq: 1 };
  // No cursor means the newest page, which is what a card opens with.
  await call(json(page), () => api.cardMessages('p-1', 'c-1'), ({ path, options }, result) => {
    assert.equal(path, '/api/projects/p-1/board/cards/c-1/messages');
    assert.equal(options.method, 'GET');
    assert.equal(options.cache, 'no-store');
    assert.equal(result.lastSeq, 1);
  });
  await call(json(page), () => api.cardMessages('p-1', 'c-1', { after: 42, limit: 200 }), ({ path }) => {
    const query = new URLSearchParams(path.split('?')[1]);
    assert.equal(query.get('after'), '42');
    assert.equal(query.get('limit'), '200');
  });
  await call(json({ seq: 3 }), () => api.postCardMessage('p-1', 'c-1', 'Look at #4'), ({ path, options }) => {
    assert.equal(path, '/api/projects/p-1/board/cards/c-1/messages');
    assert.equal(options.method, 'POST');
    assert.deepEqual(body({ options }), { text: 'Look at #4' });
  });
});

test('surfaces a 409 as a typed conflict with the server problem', async () => {
  await call(json({ error: 'board-version', version: 9 }, 409), () => api.updateCard('p-1', 'c-1', { title: 'x' }), () => {}).then(
    () => assert.fail('expected a conflict'),
    e => {
      assert.ok(e instanceof ApiError);
      assert.equal(e.status, 409);
      assert.ok(isConflict(e));
      assert.deepEqual(e.problem, { error: 'board-version', version: 9 });
    });
});

test('uses the problem detail, and unauthorized wins over it', async () => {
  await call(json({ detail: 'no such column' }, 422), () => api.deleteColumn('p-1', 'missing'), () => {}).then(
    () => assert.fail('expected an error'),
    e => { assert.equal(e.message, 'no such column'); assert.equal(e.status, 422); assert.ok(!isConflict(e)); });
  await call(new Response(null, { status: 401 }), () => api.board('p-1'), () => {}).then(
    () => assert.fail('expected an error'),
    e => assert.equal(e.message, 'unauthorized'));
});

// --- ordering and movement ---

test('orders cards by position and breaks ties by id', () => {
  const cards = [summary('b', 'col-backlog', 2048), summary('c', 'col-backlog', 1024), summary('a', 'col-backlog', 2048)];
  assert.deepEqual(orderedCards(cards).map(c => c.id), ['c', 'a', 'b']);
});

test('positions land strictly between the neighbours', () => {
  assert.equal(positionBetween(undefined, undefined), 1024);
  assert.equal(positionBetween(1024, 2048), 1536);
  assert.equal(positionBetween(undefined, 2048), 1024);
  assert.equal(positionBetween(2048, undefined), 3072);
  assert.ok(positionBetween(1024, 1025) > 1024 && positionBetween(1024, 1025) < 1025);
});

test('moves a card within its column, at the ends and in the middle', () => {
  const cards = [summary('a', 'col-backlog', 1024), summary('b', 'col-backlog', 2048), summary('c', 'col-backlog', 3072)];
  assert.deepEqual(moveCardLocally(cards, 'a', 'col-backlog', 2).map(c => c.id), ['b', 'c', 'a']);
  assert.deepEqual(moveCardLocally(cards, 'c', 'col-backlog', 0).map(c => c.id), ['c', 'a', 'b']);
  assert.deepEqual(moveCardLocally(cards, 'b', 'col-backlog', 0).map(c => c.id), ['b', 'a', 'c']);
  assert.deepEqual(moveCardLocally(cards, 'b', 'col-backlog', 1).map(c => c.id), ['a', 'b', 'c']);
  const moved = moveCardLocally(cards, 'b', 'col-backlog', 0);
  assert.equal(moved.find(c => c.id === 'b').position, 0);
  assert.deepEqual(cards.map(c => c.id), ['a', 'b', 'c'], 'the input array is not mutated');
});

test('moves a card into another column at a clamped index', () => {
  const cards = [summary('a', 'col-backlog', 1024), summary('b', 'col-backlog', 2048), summary('x', 'col-pending', 5120)];
  assert.deepEqual(moveCardLocally(cards, 'a', 'col-pending', 1).filter(c => c.columnId === 'col-pending').map(c => c.id), ['x', 'a']);
  const at = moveCardLocally(cards, 'b', 'col-done', 5).find(c => c.id === 'b');
  assert.equal(at.columnId, 'col-done');
  assert.equal(at.position, 1024, 'an empty column starts at 1024');
});

test('drop indexes count the dragged card only once, and follow the visible neighbour', () => {
  const cards = [summary('a', 'col-backlog', 1024), summary('b', 'col-backlog', 2048), summary('c', 'col-backlog', 3072)];
  assert.equal(dropIndexFor(cards, 'a', 'col-backlog', 'c'), 1);
  assert.equal(dropIndexFor(cards, 'a', 'col-backlog', 'b'), 0);
  assert.equal(dropIndexFor(cards, 'a', 'col-backlog', undefined), 2);
  assert.equal(dropIndexFor(cards, 'a', 'col-pending', undefined), 0, 'an empty target column takes the card first');
  const hidden = [summary('a', 'col-backlog', 1024), summary('h', 'col-backlog', 2048), summary('c', 'col-backlog', 3072)];
  assert.equal(dropIndexFor(hidden, 'z', 'col-backlog', 'c'), 2, 'a filtered card keeps its place');
});

test('keyboard moves stop at the edges and land at the same index in the next column', () => {
  const cards = [summary('a', 'col-backlog', 1024), summary('b', 'col-backlog', 2048),
    summary('x', 'col-pending', 1024), summary('y', 'col-pending', 2048), summary('z', 'col-pending', 3072)];
  assert.equal(moveTarget(cards, columns, 'a', 'up'), null);
  assert.deepEqual(moveTarget(cards, columns, 'a', 'down'), { columnId: 'col-backlog', index: 1 });
  assert.equal(moveTarget(cards, columns, 'b', 'down'), null);
  assert.equal(moveTarget(cards, columns, 'a', 'left'), null);
  assert.deepEqual(moveTarget(cards, columns, 'b', 'right'), { columnId: 'col-pending', index: 1 });
  assert.deepEqual(moveTarget(cards, columns, 'y', 'left'), { columnId: 'col-backlog', index: 1 });
  assert.deepEqual(moveTarget(cards, columns, 'y', 'right'), { columnId: 'col-done', index: 0 }, 'an empty column clamps the index');
  assert.equal(moveTarget([...cards, summary('w', 'col-done', 1024)], columns, 'w', 'right'), null, 'the last column has no right neighbour');
  assert.equal(moveTarget(cards, columns, 'missing', 'up'), null);
});

test('search matches the title or a label, case-insensitively', () => {
  const backlog = summary('a', 'col-backlog', 1024, { title: 'Add XFS support', labels: ['kernel', 'fs'] });
  assert.ok(matchesQuery(backlog, ''));
  assert.ok(matchesQuery(backlog, 'xfs'));
  assert.ok(matchesQuery(backlog, 'KERNEL'));
  assert.ok(!matchesQuery(backlog, 'zfs'));
});

test('a mutation response maps back onto the summary the board holds', () => {
  const full = card({
    decisions: [{ id: 'd-1', question: 'q', blocking: true, state: 'open' }, { id: 'd-2', question: 'q', blocking: true, state: 'answered' }],
    dependencies: [{ cardId: 'c-9f8e7d6c', kind: 'blocks' }], progress: 'halfway',
    acceptance: [{ id: 'ac-1', text: 'mounts', state: 'met' }, { id: 'ac-2', text: 'boots', state: 'pending' }],
    columnId: 'col-pending', position: 1536, updatedAt: '2026-12-06T11:00:00Z',
  });
  const mapped = summarizeCard(full);
  assert.equal(mapped.columnId, 'col-pending');
  assert.equal(mapped.position, 1536);
  assert.deepEqual(mapped.acceptance, { total: 2, met: 1 });
  assert.equal(mapped.blockingDecisions, 1);
  assert.deepEqual(mapped.dependencies, ['c-9f8e7d6c']);
  assert.equal(mapped.progress, 'halfway');
  assert.equal(mapped.updatedAt, '2026-12-06T11:00:00Z');
  // A summary-shaped response keeps the prior progress counts rather than inventing zeros.
  const kept = summarizeCard({ id: 'c-1', columnId: 'col-backlog', position: 1024, title: 't', updatedAt: '2026-12-06T11:00:00Z' }, mapped);
  assert.deepEqual(kept.acceptance, { total: 2, met: 1 });
  assert.equal(kept.blockingDecisions, 1);
  // A full response that cleared fields clears them here too instead of resurrecting the old ones.
  const cleared = summarizeCard(card({ priority: null, progress: null, parentId: null, decisions: [] }), mapped);
  assert.equal(cleared.priority, null);
  assert.equal(cleared.progress, null);
  assert.equal(cleared.parentId, null);
  assert.equal(cleared.blockingDecisions, 0);
});
