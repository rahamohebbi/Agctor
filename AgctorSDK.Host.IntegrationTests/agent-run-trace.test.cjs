const test = require('node:test');
const assert = require('node:assert/strict');
require('../AgctorSDK.Host/wwwroot/js/dashboard/agent-run-trace.js');

const stream = () => ({ cursor: -1, requests: new Map() });
const event = (sequence, from, to, outcome, id, extra) => ({
    sequence, at: new Date(sequence * 1000).toISOString(),
    route: { from, to, exchangeId: id, outcome, ...extra }
});
const { collect } = globalThis.AgctorRunTrace;
test('nested model trips preserve direction, phase, provider, timing and cursor across pages', () => {
    const state = stream();
    const call = event(2, 'Coder', 'Ollama', 'started', 'call',
        { toKind: 'llm', toDetail: 'gemma4:4b', phase: 'Code', brief: 'Draft file 1 of 2' });
    const sent = collect([event(1, 'Tech Lead', 'Coder', 'started', 'turn'), call], state);
    assert.equal(sent[1].to, 'Ollama · gemma4:4b');
    assert.equal(sent[1].detail, 'Draft file 1 of 2');
    assert.equal(sent[1].tone, 'model');
    const received = collect([call,
        event(3, 'Ollama', 'Coder', 'completed', 'call',
            { fromKind: 'llm', fromDetail: 'gemma4:4b', durationMs: 42 }),
        event(4, 'Coder', 'Tech Lead', 'completed', 'turn')], state);
    assert.deepEqual(received.map(row => [row.from, row.to, row.elapsed]), [
        ['Ollama · gemma4:4b', 'Coder', '42 ms'], ['Coder', 'Tech Lead', '3.00 s']]);
    assert.equal(state.requests.size, 0);
    assert.deepEqual(collect([call], state), []);
});
test('a failed model response and an unrelated tool event never create synthetic calls', () => {
    const state = stream();
    const log = collect([event(2, 'Ollama · test', 'Director', 'failed', 'failed',
        { fromKind: 'llm', fromDetail: 'test', durationMs: 0 }),
        { sequence: 4, agent: 'Sandbox', kind: 'observation', message: 'Started' }], state);
    assert.equal(log[0].from, 'Ollama · test');
    assert.equal(log[0].tone, 'error');
    assert.equal(log[0].elapsed, '0 ms');
    assert.equal(log[1].routed, false);
    assert.equal(log[1].elapsed, '');
    const [evidence] = collect([event(5, 'Render', 'Video engine', 'reported', 'evidence',
        { fromKind: 'tool', toKind: 'model' })], state);
    assert.equal(evidence.routed, false);
});
