import { it } from 'vitest';

it('never resolves and times out', { timeout: 300 }, async () => {
    await new Promise(() => {});
});

it('leaves a timer running', () => {
    setInterval(() => {}, 1000);
});

// Only when the adapter's own tests ask for it: blocks the worker forever, which
// Vitest's testTimeout cannot interrupt.
it.runIf(process.env.VITEST_ADAPTER_FIXTURE_HANG === '1')('loops forever', () => {
    for (;;) { /* hang */ }
});
