import assert from 'node:assert/strict';
import { test } from 'node:test';
import { AGENT_STATUS_LABELS, AUTOMATIC_EVIDENCE_TITLE, isAutomaticEvidence, shortSha, urlLabel, workAgentStatus, workKind, workLabel, workTarget, workTitle } from '../src/work';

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

test('a work row shows a live agent status only when there is one to show', () => {
  const agents = [{ id: 'a-run', closed: false }, { id: 'a-closed', closed: true }];
  assert.deepEqual(
    workAgentStatus({ kind: 'agent', target: 'a-run', agentStatus: { status: 'running', detail: ' Reading the transcript ', task: ' Fix the restart ' } }, agents),
    { status: 'running', label: 'Working', detail: 'Reading the transcript', task: 'Fix the restart' });
  assert.deepEqual(workAgentStatus({ kind: 'agent', target: 'a-run', agentStatus: { status: 'waiting_for_quota' } }, agents),
    { status: 'waiting_for_quota', label: 'Waiting for quota', detail: undefined, task: undefined });
  assert.equal(workAgentStatus({ kind: 'agent', target: 'a-run' }, agents), null, 'a deleted agent carries no status');
  assert.equal(workAgentStatus({ kind: 'agent', target: 'a-closed', agentStatus: { status: 'idle' } }, agents), null,
    'a closed agent shows nothing rather than an empty badge');
  assert.equal(workAgentStatus({ kind: 'task', target: '12', agentStatus: { status: 'running' } }, agents), null,
    'an item naming no agent carries none');
  assert.equal(workAgentStatus({ kind: 'task', target: '12', agentId: 'a-closed', agentStatus: { status: 'running' } }, agents), null,
    'a closed agent is silent on the work it once did');
  assert.equal(workAgentStatus({ kind: 'task', target: '12', agentId: 'a-run', agentStatus: { status: 'idle' } }, agents)?.label, 'Idle',
    'work an agent did names that agent, and it reads like any other row');
  assert.equal(workAgentStatus({ kind: 'agent', target: 'a-run', agentStatus: { status: 'sleeping' } }, agents), null,
    'a status this build does not know is not guessed at');
  assert.equal(workAgentStatus({ agentId: 'a-run', task: '3', agentStatus: { status: 'paused' } }, agents)?.label, 'Paused',
    'a phase 1 row that names an agent reads the same way');
  assert.deepEqual(Object.keys(AGENT_STATUS_LABELS).sort(),
    ['error', 'idle', 'paused', 'running', 'waiting_for_network', 'waiting_for_quota', 'waiting_for_slot'],
    'every status the server can serve has a word');
});

test('only evidence the server flagged as automatic is marked', () => {
  assert.equal(isAutomaticEvidence({ automatic: true, kind: 'test' }), true);
  assert.equal(isAutomaticEvidence({ kind: 'test' }), false, 'hand-added test evidence stays ordinary');
  assert.equal(isAutomaticEvidence({ automatic: false }), false);
  assert.equal(isAutomaticEvidence({}), false);
  assert.match(AUTOMATIC_EVIDENCE_TITLE, /completion check/);
});
