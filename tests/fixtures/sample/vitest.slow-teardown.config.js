// For the adapter's test of a global teardown that takes longer than teardownTimeout.
export default {
    test: {
        include: ['test/nested/**/*.test.ts'],
        globalSetup: ['./global-teardown-slow.js'],
        teardownTimeout: 500,
    },
};
