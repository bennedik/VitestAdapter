// For the adapter's test of a global teardown that blocks the event loop forever.
export default {
    test: {
        include: ['test/nested/**/*.test.ts'],
        globalSetup: ['./global-teardown-blocks.js'],
        teardownTimeout: 500,
    },
};
