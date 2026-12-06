import { describe, it, beforeAll, expect } from 'vitest';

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
