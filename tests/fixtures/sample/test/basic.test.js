import { describe, it, expect } from 'vitest';

it('top-level test outside any describe', () => {
    expect(1 + 1).toBe(2);
});

describe('basics', () => {
    it('passes', () => {
        expect(true).toBe(true);
    });

    it('fails with a stack', () => {
        expect({ a: 1, b: 2 }).toEqual({ a: 1, b: 3 });
    });

    it('writes console output', () => {
        console.log('output of console test');
        console.error('error output of console test');
    });

    it('writes nothing', () => {
        expect(2).toBe(2);
    });

    it.skip('is skipped', () => {});

    it.todo('is a todo');
});

describe('names', () => {
    it('same title', () => {});
    it('same title', () => {});
    it('same title', () => {
        throw new Error('third duplicate fails');
    });

    it('has "double quotes" in it', () => {});
    it('has :: a separator', () => {});
    it('has > an arrow', () => {});

    it.each([
        [1, 1, 2],
        [2, 2, 4],
        [3, 3, 7],
    ])('add(%i, %i) = %i', (a, b, expected) => {
        expect(a + b).toBe(expected);
    });
});

// Another suite and title, but Vitest 5 names it "names > has > an arrow" like the
// test above: selecting one must not run the other.
describe('names > has', () => {
    it('an arrow', () => {});
});

describe('level 1', () => {
    describe('level 2', () => {
        describe('level 3', () => {
            it('deeply nested', () => {
                console.log('from deeply nested');
            });
        });
        it('in level 2', () => {});
    });
});
