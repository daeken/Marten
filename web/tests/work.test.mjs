import assert from 'node:assert/strict';
import { test } from 'node:test';
import { AUTOMATIC_EVIDENCE_TITLE, isAutomaticEvidence, shortSha, urlLabel, workKind, workLabel, workTarget, workTitle } from '../src/work';

const name = id => id === 'task-1' ? 'board-ui' : id;

test('each work kind reads the way a person would say it', () => {
  assert.equal(workLabel({ kind: 'task', target: '12' }, name), 'Task 12');
  assert.equal(workLabel({ kind: 'task', target: '#12' }, name), 'Task 12');
  assert.equal(workLabel({ kind: 'agent', target: 'task-1' }, name), 'board-ui', 'an agent id reads as its name');
  assert.equal(workLabel({ kind: 'agent', target: 'ghost' }, name), 'ghost', 'an unknown agent stays the id');
  assert.equal(workLabel({ kind: 'pr', target: '85' }, name), 'PR #85');
  assert.equal(workLabel({ kind: 'pr', target: '#85' }, name), 'PR #85');
  assert.equal(workLabel({ kind: 'session', target: 'ses-42' }, name), 'Session ses-42');
  assert.equal(workLabel({ kind: 'arxiv', target: '2401.1' }, name), 'arxiv 2401.1', 'an unknown kind still names itself');
  assert.equal(workLabel({ kind: 'task' }, name), 'Task');
});

test('a task work item carries the title the board resolved', () => {
  assert.equal(workTitle({ kind: 'task', target: '12', taskTitle: 'Resolve work titles' }), 'Resolve work titles');
  assert.equal(workTitle({ kind: 'task', target: '12' }), undefined, 'a task that is gone leaves no title');
  assert.equal(workTitle({ kind: 'task', target: '12', title: 'attached by hand', taskTitle: 'live' }), 'attached by hand',
    'a hand-written title still wins');
});

test('commit shas are shortened to the seven git prints, and only those', () => {
  assert.equal(shortSha('abcdef1234567890abcdef'), 'abcdef1');
  assert.equal(shortSha('  abc12  '), 'abc12');
  assert.equal(workLabel({ kind: 'commit', target: 'abcdef1234567890' }), 'abcdef1');
  assert.equal(workLabel({ kind: 'url', target: 'https://github.com/daeken/Marten/pull/85?w=1' }), 'github.com/daeken/Marten/pull/85');
  assert.equal(urlLabel('https://example.test/'), 'example.test');
  assert.equal(urlLabel('example.test/design'), 'example.test/design', 'a URL without a scheme is already readable');
});

test('a phase 1 work item still reads', () => {
  const legacy = { agentId: 'task-1', task: '#3', note: 'mount work' };
  assert.equal(workKind(legacy), 'task');
  assert.equal(workTarget(legacy), '#3');
  assert.equal(workTitle(legacy), 'mount work');
  assert.equal(workKind({ agentId: 'task-1' }), 'agent');
  assert.equal(workTarget({ agentId: 'task-1' }), 'task-1');
  assert.equal(workKind({}), 'work');
  assert.equal(workTitle({ kind: 'task', target: '12', note: 'ignored' }), undefined, 'notes belong to the old shape');
});

test('only evidence the server flagged as automatic is marked', () => {
  assert.equal(isAutomaticEvidence({ automatic: true, kind: 'test' }), true);
  assert.equal(isAutomaticEvidence({ kind: 'test' }), false, 'hand-added test evidence stays ordinary');
  assert.equal(isAutomaticEvidence({ automatic: false }), false);
  assert.equal(isAutomaticEvidence({}), false);
  assert.match(AUTOMATIC_EVIDENCE_TITLE, /completion check/);
});
