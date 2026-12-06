// For the adapter's test of an unbounded teardownTimeout (must not overflow its timer).
export default {
    test: {
        include: ['test/nested/**/*.test.ts'],
        teardownTimeout: Infinity,
    },
};
