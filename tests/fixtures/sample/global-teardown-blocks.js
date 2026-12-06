export default function setup() {
    return function teardown() {
        for (;;) { /* blocks the event loop, and with it every timer of the runner */ }
    };
}
