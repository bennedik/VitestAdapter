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
});
