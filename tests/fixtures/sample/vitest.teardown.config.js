// For the adapter's test of a global teardown that throws.
export default {
    test: {
        include: ['test/nested/**/*.test.ts'],
        globalSetup: ['./global-teardown-fails.js'],
    },
};
