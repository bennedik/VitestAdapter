import { describe, it, beforeAll, afterAll, expect } from 'vitest';

describe('suite with failing beforeAll', () => {
    beforeAll(() => {
        throw new Error('beforeAll exploded');
    });

    it('cannot run 1', () => {});
    it('cannot run 2', () => {});
});

describe('suite without problems', () => {
    it('runs', () => {
        expect(1).toBe(1);
    });
});

describe('suite with failing afterAll', () => {
    afterAll(() => {
        throw new Error('afterAll exploded');
    });

    it('passes before the hook fails', () => {});
    it.skip('is skipped on purpose', () => {});
    // Its name must not swallow the synthetic test that reports the afterAll error.
    it('(suite error)', () => {});
});

describe('suite without tests', () => {
    afterAll(() => {
        throw new Error('afterAll of an empty suite exploded');
    });
});
