import { describe, it, expect } from 'vitest';

// The last file alphabetically, with many tests: Visual Studio's built-in runner
// stopped before such a file.
describe('last file', () => {
    for (let i = 1; i <= 150; i++) {
        it(`generated test ${i}`, () => {
            expect(i).toBeGreaterThan(0);
        });
    }
});
