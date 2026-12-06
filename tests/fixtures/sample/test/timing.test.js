import { it } from 'vitest';

it('never resolves and times out', { timeout: 300 }, async () => {
    await new Promise(() => {});
});

it('leaves a timer running', () => {
    setInterval(() => {}, 1000);
});

// Only when the adapter's own tests ask for it. "sync" blocks the worker forever, which
// Vitest's testTimeout cannot interrupt; "async" waits forever with no timeout.
const hang = process.env.VITEST_ADAPTER_FIXTURE_HANG;
it.runIf(hang === 'sync' || hang === 'async')('hangs', { timeout: 0 }, () => {
    if (hang === 'async') return new Promise(() => {});
    for (;;) { /* hang */ }
});
