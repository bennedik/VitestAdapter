import { it } from 'vitest';
import { missing } from './does-not-exist.js';

it('never collected', () => {
    missing();
});
