import { describe, afterAll } from 'vitest';

// A file without any test: the error of this hook is the only sign that something failed.
describe('suite without tests', () => {
    afterAll(() => {
        throw new Error('afterAll of an empty suite exploded');
    });
});
