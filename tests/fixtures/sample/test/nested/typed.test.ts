import { describe, it, expect } from 'vitest';

function greet(name: string): string {
    return `hello ${name}`;
}

describe('typescript', () => {
    it('greets', () => {
        expect(greet('vitest')).toBe('hello vitest');
    });
});
