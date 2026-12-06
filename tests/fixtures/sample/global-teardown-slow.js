export default function setup() {
    return function teardown() {
        return new Promise((resolve) => setTimeout(resolve, 60_000));
    };
}
