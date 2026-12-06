export default function setup() {
    return function teardown() {
        throw new Error('global teardown exploded');
    };
}
