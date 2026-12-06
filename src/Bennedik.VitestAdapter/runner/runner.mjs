// Node side of the Vitest VSTest adapter.
//
// Usage: node runner.mjs   (request as JSON on stdin)
//
// Request:
//   { "mode": "discover" | "run",
//     "root": "<absolute project root>",
//     "config": "<optional vitest config path>",
//     "files": null | [ { "file": "<absolute path>",
//                         "names": null | [ ["describe", "title"], ... ],
//                         "ids": null | [ "<Vitest task id>", ... ] } ] }
//
// "ids" is sent for a file when a selected test shares its name with another test of
// the file; the name pattern alone would run all of them.
//
// Output: one protocol message per line on stdout, prefixed with MARKER. Anything
// else Vitest prints goes to stderr.
//
// This file is shipped inside the adapter dll and must not import anything except
// Node built-ins and the project's own Vitest.

import { createRequire } from 'node:module';
import path from 'node:path';
import { pathToFileURL } from 'node:url';

const MARKER = '@@vitest-adapter@@ ';
const PROTOCOL_VERSION = 1;
const MIN_VITEST_MAJOR = 4;
// Closing Vitest runs the global teardown. Wait as long as Vitest's own CLI would
// (teardownTimeout, default 10 s), plus a margin for closing the pool and servers.
const DEFAULT_TEARDOWN_TIMEOUT_MS = 10000;
const CLOSE_MARGIN_MS = 5000;
// The longest delay setTimeout accepts; a longer one fires after 1 ms.
const MAX_TIMER_MS = 2147483647;
// A finished test's result is held this long for console output that arrives late,
// then sent even if its file has not finished (a later test may hang).
const RESULT_HOLD_MS = 1000;

// ---------------------------------------------------------------------------
// Output

let pendingWrites = 0;
let drainResolvers = [];

function send(message) {
    pendingWrites++;
    process.stdout.write(MARKER + JSON.stringify(message) + '\n', () => {
        pendingWrites--;
        if (pendingWrites === 0) {
            const resolvers = drainResolvers;
            drainResolvers = [];
            for (const resolve of resolvers) resolve();
        }
    });
}

function flushed() {
    return pendingWrites === 0 ? Promise.resolve() : new Promise((resolve) => drainResolvers.push(resolve));
}

async function exit(code) {
    await flushed();
    process.exit(code);
}

function serializeError(error) {
    if (error == null) return { message: 'Unknown error' };
    if (typeof error !== 'object') return { message: String(error) };
    const result = {
        name: error.name,
        message: error.message ?? String(error),
        stack: error.stack,
        diff: error.diff,
    };
    if (Array.isArray(error.stacks)) {
        result.frames = error.stacks.map((s) => ({
            method: s.method,
            file: s.file,
            line: s.line,
            column: s.column,
        }));
    }
    return result;
}

// ---------------------------------------------------------------------------
// Test identity

/** Names from the outermost describe to the test title. */
function namePath(test) {
    const names = [test.name];
    for (let p = test.parent; p && p.type === 'suite'; p = p.parent) {
        names.unshift(p.name);
    }
    return names;
}

/**
 * Computes the fully qualified names of all tests in a module, in collection
 * order. Duplicates get " [2]", " [3]", ... so every name is unique. Discovery and
 * runs both call this on the complete task tree of the file, so they agree.
 */
function computeFqns(module) {
    const byId = new Map();
    const used = new Set();
    const rel = module.relativeModuleId.replace(/\\/g, '/');
    const tests = [...module.children.allTests()];
    for (const test of tests) {
        const base = [rel, ...namePath(test)].join(' > ');
        let fqn = base;
        for (let n = 2; used.has(fqn); n++) fqn = `${base} [${n}]`;
        used.add(fqn);
        byId.set(test.id, fqn);
    }

    // Tests whose full name (as Vitest's testNamePattern sees it) is not unique in
    // the file cannot be selected by name alone.
    const countByName = new Map();
    for (const test of tests) {
        const name = namePath(test).join(' ');
        countByName.set(name, (countByName.get(name) ?? 0) + 1);
    }
    byId.ambiguous = new Set(tests.filter((t) => countByName.get(namePath(t).join(' ')) > 1).map((t) => t.id));

    // Every suite and the file get a name for a synthetic "(suite error)" test, whether
    // or not they fail, so the name of one does not depend on which others fail. They
    // come after the tests and share their namespace, so they cannot collide.
    byId.synthetic = new Map();
    for (const owner of [module, ...module.children.allSuites()]) {
        const base = [rel, ...syntheticNames(module, owner)].join(' > ');
        let fqn = base;
        for (let n = 2; used.has(fqn); n++) fqn = `${base} [${n}]`;
        used.add(fqn);
        byId.synthetic.set(owner.id, fqn);
    }
    return byId;
}

const SUITE_ERROR_TITLE = '(suite error)';
const FILE_ERROR_TITLE = '(file error)';

function syntheticNames(module, owner) {
    return owner === module ? [FILE_ERROR_TITLE] : [...namePath(owner), SUITE_ERROR_TITLE];
}

/** The synthetic test that carries the errors of a suite or module. */
function suiteErrorInfo(module, owner, fqns) {
    return {
        fqn: fqns.synthetic.get(owner.id),
        file: module.moduleId,
        relativeFile: module.relativeModuleId.replace(/\\/g, '/'),
        names: syntheticNames(module, owner),
        line: owner.location?.line ?? 1,
        column: owner.location?.column ?? 0,
    };
}

/**
 * Messages for the errors of a file and its suites that no test result carries:
 * a file without tests that failed (load error), or a suite / file error (e.g. a
 * failing afterAll, or a hook of a describe without tests).
 */
function ownerErrorMessages(module, fqns, isShown) {
    const messages = [];
    const moduleErrors = module.errors();
    if (moduleErrors.length > 0 && !isShown(module)) {
        messages.push(fqns.size === 0
            ? { type: 'moduleError', module: moduleInfo(module), errors: moduleErrors.map(serializeError) }
            : { type: 'suiteError', test: suiteErrorInfo(module, module, fqns), errors: moduleErrors.map(serializeError) });
    }
    for (const suite of module.children.allSuites()) {
        const errors = suite.errors();
        if (errors.length > 0 && !isShown(suite)) {
            messages.push({ type: 'suiteError', test: suiteErrorInfo(module, suite, fqns), errors: errors.map(serializeError) });
        }
    }
    return messages;
}

function testInfo(test, fqns) {
    return {
        fqn: fqns.get(test.id),
        id: test.id,
        ambiguous: fqns.ambiguous?.has(test.id) ?? false,
        file: test.module.moduleId,
        relativeFile: test.module.relativeModuleId.replace(/\\/g, '/'),
        names: namePath(test),
        line: test.location?.line ?? 0,
        column: test.location?.column ?? 0,
        mode: test.options.mode,
        tags: Array.isArray(test.tags) ? test.tags : [],
    };
}

function moduleInfo(module) {
    return {
        file: module.moduleId,
        relativeFile: module.relativeModuleId.replace(/\\/g, '/'),
    };
}

// ---------------------------------------------------------------------------
// Vitest loading

async function loadVitest(root) {
    const require = createRequire(path.join(root, 'package.json'));
    let entry;
    let version = 'unknown';
    try {
        entry = require.resolve('vitest/node');
    } catch (e) {
        throw new Error(`Vitest is not installed in ${root} (could not resolve "vitest/node"). Run "npm install" there.`);
    }
    try {
        version = require('vitest/package.json').version;
    } catch {
        // Not fatal: the package may not export package.json.
    }
    const major = Number.parseInt(version, 10);
    if (Number.isFinite(major) && major < MIN_VITEST_MAJOR) {
        throw new Error(`Vitest ${version} is installed in ${root}; this adapter needs Vitest ${MIN_VITEST_MAJOR}.0 or later.`);
    }
    const module = await import(pathToFileURL(entry).href);
    return { module, version };
}

async function createVitestInstance(vitestNode, request, reporter) {
    const options = {
        watch: false,
        root: request.root,
        includeTaskLocation: true,
        passWithNoTests: true,
        reporters: [reporter],
        coverage: { enabled: false },
    };
    if (request.config) options.config = request.config;
    return vitestNode.createVitest('test', options, {}, { stdout: process.stderr, stderr: process.stderr });
}

/**
 * Closes Vitest, which runs the global teardown, and reports how that went, as Vitest's
 * own CLI does:
 * - Vitest 4.0 rejects close() when the teardown throws, and its CLI fails the run:
 *   the rejection is thrown here (whatever its reason, even none), unless the work
 *   already failed.
 * - Vitest 4.1 only logs such errors ("error during close") and its CLI passes: they
 *   become warnings.
 * - Closing is given teardownTimeout (Vitest's setting for how long to wait for close,
 *   default 10 s) plus a margin. If it takes longer, the request ends with a warning;
 *   any error the teardown would still raise is not seen. (Vitest's CLI waits for the
 *   teardown however long it takes.)
 * The C# side is told the deadline first ("closing"), so it waits that long.
 */
async function closeVitest(vitest, workFailed) {
    if (!vitest) return;
    const configured = Number(vitest.config?.teardownTimeout);
    const teardownTimeout = configured > 0 ? configured : DEFAULT_TEARDOWN_TIMEOUT_MS;
    // The same bounded value for the timer and the announcement (also for Infinity).
    const deadline = Math.min(teardownTimeout + CLOSE_MARGIN_MS, MAX_TIMER_MS);
    send({ type: 'closing', timeoutMs: deadline });
    // Writes to a pipe are asynchronous on Linux and macOS: a synchronous teardown could
    // block the event loop while "closing" is still buffered, and the host would never
    // start enforcing the deadline.
    await flushed();

    const logged = [];
    const logger = vitest.logger;
    const originalError = logger?.error;
    if (typeof originalError === 'function') {
        logger.error = function (...args) {
            if (args[0] === 'error during close') logged.push(args[1]);
            return originalError.apply(this, args);
        };
    }
    let timer;
    let outcome;
    try {
        outcome = await Promise.race([
            vitest.close().then(() => ({ status: 'closed' }), (reason) => ({ status: 'rejected', reason })),
            new Promise((resolve) => { timer = setTimeout(() => resolve({ status: 'timedOut' }), deadline); }),
        ]);
    } finally {
        clearTimeout(timer);
        if (typeof originalError === 'function') logger.error = originalError;
    }
    for (const error of logged) {
        send({ type: 'log', level: 'warning', message: `Vitest reported an error while closing (e.g. in a global teardown) and does not fail the run for it: ${describeError(error)}` });
    }
    if (outcome.status === 'timedOut') {
        send({ type: 'log', level: 'warning', message: `Vitest did not finish closing within ${deadline / 1000} s (teardownTimeout ${teardownTimeout / 1000} s + ${CLOSE_MARGIN_MS / 1000} s); the global teardown may not have completed, and an error it raises later is not reported. Raise teardownTimeout in the Vitest config if it needs longer.` });
    } else if (outcome.status === 'rejected') {
        const error = outcome.reason instanceof Error
            ? outcome.reason
            : new Error(`Vitest failed to close (the global teardown may have failed); it rejected with ${describeError(outcome.reason)}.`);
        if (!workFailed) throw error;
        send({ type: 'log', level: 'warning', message: `Vitest also failed to close: ${describeError(error)}` });
    }
}

function describeError(error) {
    if (error === undefined) return 'no reason (undefined)';
    if (error === null) return 'null';
    return error.stack ?? error.message ?? String(error);
}

/** A key for comparing file paths: case-insensitive only where the file system is (Windows). */
function normalizePath(file) {
    const resolved = path.resolve(file).replace(/\\/g, '/');
    return process.platform === 'win32' ? resolved.toLowerCase() : resolved;
}

function escapeRegExp(text) {
    return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

// ---------------------------------------------------------------------------
// Discovery

async function discover(vitestNode, request) {
    const reporter = {};
    const vitest = await createVitestInstance(vitestNode, request, reporter);
    let failed = true;
    try {
        const filters = request.files ? request.files.map((f) => f.file) : [];
        // Vitest 5 parses the files statically by default: loops, test.each and files
        // that fail to load would not show as they run. Vitest 4 ignores the option.
        const result = await vitest.collect(filters, { staticParse: false });
        for (const module of result.testModules) {
            const fqns = computeFqns(module);
            for (const test of module.children.allTests()) {
                send({ type: 'test', test: testInfo(test, fqns) });
            }
            // E.g. a file that fails to load, or a describe callback that throws.
            for (const message of ownerErrorMessages(module, fqns, () => false)) send(message);
        }
        for (const error of result.unhandledErrors ?? []) {
            send({ type: 'log', level: 'error', message: `Vitest error during discovery: ${error?.stack ?? error?.message ?? error}` });
        }
        failed = false;
        return 'passed';
    } finally {
        await closeVitest(vitest, failed);
    }
}

// ---------------------------------------------------------------------------
// Run

class AdapterReporter {
    constructor() {
        this.fqnsByModule = new Map();   // moduleId -> Map(testId -> fqn)
        this.logsByTask = new Map();     // taskId -> [{type, content}]
        this.held = new Map();           // moduleId -> [{ test, at }] finished, not yet sent
        this.reported = new Set();       // testId
        this.selections = new Map();     // normalized moduleId -> { pattern, ids } (partial runs)
        this.shownErrors = new Set();    // id of a module/suite whose errors a test result carried
        this.timer = setInterval(() => this.sendHeld(Date.now() - RESULT_HOLD_MS), 250);
        this.timer.unref();
    }

    fqnsFor(module) {
        let fqns = this.fqnsByModule.get(module.moduleId);
        if (!fqns) {
            fqns = computeFqns(module);
            this.fqnsByModule.set(module.moduleId, fqns);
        }
        return fqns;
    }

    onTestModuleCollected(module) {
        this.fqnsFor(module);
    }

    onTestCaseReady(test) {
        // Tests filtered out of this run (and it.skip / it.todo) are reported as
        // ready too; only announce tests that will actually run.
        if (test.options.mode === 'skip' || test.options.mode === 'todo') return;
        send({ type: 'start', test: testInfo(test, this.fqnsFor(test.module)) });
    }

    onTestCaseResult(test) {
        // Console output arrives asynchronously, so hold the result briefly; the
        // timer or the end of the file sends it.
        let list = this.held.get(test.module.moduleId);
        if (!list) this.held.set(test.module.moduleId, list = []);
        list.push({ test, at: Date.now() });
    }

    onUserConsoleLog(log) {
        const key = log.taskId ?? '';
        let list = this.logsByTask.get(key);
        if (!list) this.logsByTask.set(key, list = []);
        list.push({ type: log.type, content: log.content });
    }

    onTestModuleEnd(module) {
        this.flushModule(module);
    }

    /** Sends held results that finished before `before` (all of them if omitted). */
    sendHeld(before = Infinity) {
        for (const [moduleId, list] of this.held) {
            const keep = list.filter((entry) => entry.at > before);
            for (const entry of list) if (entry.at <= before) this.report(entry.test);
            if (keep.length > 0) this.held.set(moduleId, keep);
            else this.held.delete(moduleId);
        }
    }

    isRequested(test) {
        const selection = this.selections.get(normalizePath(test.module.moduleId));
        if (!selection) return true;
        if (selection.ids && !selection.ids.has(test.id)) return false;
        return selection.pattern.test(namePath(test).join(' '));
    }

    report(test) {
        if (this.reported.has(test.id)) return;
        const result = test.result();
        if (result.state === 'pending') return;
        this.reported.add(test.id);
        if (result.state === 'skipped' && !this.isRequested(test)) return;
        this.emitResult(test, result);
    }

    flushModule(module) {
        const held = this.held.get(module.moduleId) ?? [];
        this.held.delete(module.moduleId);
        for (const entry of held) this.report(entry.test);

        // Tests without onTestCaseResult (e.g. a suite failed in beforeAll) still
        // need a result.
        const tests = [...module.children.allTests()];
        for (const test of tests) this.report(test);

        const fqns = this.fqnsFor(module);
        for (const test of tests) {
            const logs = this.logsByTask.get(test.id);
            if (logs && this.reported.has(test.id)) {
                // Arrived after the result was sent.
                this.logsByTask.delete(test.id);
                send({ type: 'output', module: moduleInfo(module), test: testInfo(test, fqns), output: logs });
            }
        }

        // Errors no test result carries, e.g. a failing afterAll after passing tests, or
        // a hook of a describe without tests. Each is sent once.
        for (const message of ownerErrorMessages(module, fqns, (owner) => this.shownErrors.has(owner.id))) {
            send(message);
        }
        for (const owner of [module, ...module.children.allSuites()]) {
            if (owner.errors().length > 0) this.shownErrors.add(owner.id);
        }

        // Console output of hooks and module-level code: not owned by a test.
        const ownIds = [module.id, ...[...module.children.allSuites()].map((s) => s.id)];
        for (const id of ownIds) {
            const logs = this.logsByTask.get(id);
            if (logs) {
                this.logsByTask.delete(id);
                send({ type: 'output', module: moduleInfo(module), output: logs });
            }
        }
    }

    emitResult(test, result) {
        let outcome = result.state;             // passed | failed | skipped
        let errors = (result.errors ?? []).map(serializeError);
        if (outcome === 'skipped' && wasSkippedBySuiteFailure(test)) {
            // Skipped because a beforeAll (or the suite itself) failed: fail with that error.
            const inherited = [];
            for (let p = test.parent; p; p = p.type === 'module' ? null : p.parent) {
                const own = p.errors();
                if (own.length > 0) {
                    inherited.unshift(...own);
                    this.shownErrors.add(p.id);
                }
            }
            if (inherited.length > 0) {
                outcome = 'failed';
                errors = inherited.map(serializeError);
            }
        }
        const diagnostic = test.diagnostic();
        const logs = this.logsByTask.get(test.id) ?? [];
        this.logsByTask.delete(test.id);
        send({
            type: 'result',
            test: testInfo(test, this.fqnsFor(test.module)),
            outcome,
            durationMs: diagnostic?.duration ?? 0,
            retryCount: diagnostic?.retryCount ?? 0,
            note: result.note,
            errors,
            output: logs,
        });
    }

    onTestRunEnd(modules, unhandledErrors, reason) {
        for (const module of modules) this.flushModule(module);
        this.sendHeld();
        const orphanLogs = [...this.logsByTask.values()].flat();
        if (orphanLogs.length > 0) send({ type: 'output', module: null, output: orphanLogs });
        this.logsByTask.clear();
        if (unhandledErrors && unhandledErrors.length > 0) {
            send({ type: 'unhandledErrors', errors: unhandledErrors.map(serializeError) });
        }
        // Several Vitest runs in one request (Vitest 4.0): keep the worst reason.
        this.reason = this.reason === 'failed' ? 'failed' : reason;
    }
}

/**
 * A test that was meant to run but never started: Vitest skipped it because a hook or
 * its suite failed. Not it.skip / it.todo / filtered out (options.mode), and not a test
 * that ran and skipped itself (ctx.skip(); its result has a duration).
 */
function wasSkippedBySuiteFailure(test) {
    if (test.options.mode === 'skip' || test.options.mode === 'todo') return false;
    return test.task?.result?.duration === undefined;
}

/** True for Vitest 4.0, which ignores a specification's testNamePattern and testIds. */
function lacksSpecFilters(version) {
    const [major, minor] = version.split('.').map((n) => Number.parseInt(n, 10));
    return major === 4 && minor === 0;
}

/** True for Vitest 5+, whose specifications select tests by their exact full names. */
function hasTestNames(version) {
    return Number.parseInt(version, 10) >= 5;
}

function namePattern(names) {
    return new RegExp(`^(?:${names.map((n) => escapeRegExp(n.join(' '))).join('|')})$`);
}

async function run(vitestNode, request, version) {
    const reporter = new AdapterReporter();
    const vitest = await createVitestInstance(vitestNode, request, reporter);
    let failed = true;
    try {
        if (!request.files) {
            try {
                await vitest.start();
            } catch (error) {
                // Even with passWithNoTests, start() ends the run and then throws when
                // the project has no test files. That is not a failure here.
                if (error?.code !== 'VITEST_FILES_NOT_FOUND') throw error;
            }
        } else {
            const wanted = new Map();
            for (const entry of request.files) {
                wanted.set(normalizePath(entry.file), entry);
            }
            const all = await vitest.globTestSpecifications();
            const specs = [];
            const patterns = new Map(); // spec -> name pattern
            const found = new Set();
            for (const spec of all) {
                const key = normalizePath(spec.moduleId);
                const entry = wanted.get(key);
                if (!entry) continue;
                found.add(key);
                if (entry.names && entry.names.length > 0) {
                    const pattern = namePattern(entry.names);
                    // Vitest 5 matches a pattern against "suite > test", 4.x against
                    // "suite test"; 5 also takes the exact full names.
                    if (hasTestNames(version)) spec.testNames = entry.names.map((n) => n.join(' > '));
                    else spec.testNamePattern = pattern;
                    // Vitest 4.1+ runs a test only if it matches both the names and the
                    // ids. 4.0 ignores both here (see below).
                    const ids = entry.ids && entry.ids.length > 0 ? new Set(entry.ids) : null;
                    if (ids) spec.testIds = [...ids];
                    reporter.selections.set(key, { pattern, ids });
                    patterns.set(spec, pattern);
                }
                specs.push(spec);
            }
            for (const [key, entry] of wanted) {
                if (!found.has(key)) {
                    send({ type: 'log', level: 'warning', message: `Not a Vitest test file of this project (any more): ${entry.file}` });
                }
            }
            if (specs.length > 0) {
                // standalone() is 4.1+; 4.0 has init() (deprecated in 4.1).
                if (typeof vitest.standalone === 'function') await vitest.standalone();
                else await vitest.init();
                if (!lacksSpecFilters(version)) {
                    await vitest.runTestSpecifications(specs, false);
                } else {
                    // Vitest 4.0 only has a global name pattern: one run per file that
                    // selects tests by name, and one run for the files that run whole,
                    // so a pattern never selects tests in another file.
                    const groups = specs.filter((s) => patterns.has(s)).map((s) => ({ specs: [s], pattern: patterns.get(s) }));
                    const whole = specs.filter((s) => !patterns.has(s));
                    if (whole.length > 0) groups.push({ specs: whole, pattern: undefined });
                    for (const group of groups) {
                        vitest.setGlobalTestNamePattern(group.pattern ?? '');
                        await vitest.runTestSpecifications(group.specs, false);
                    }
                }
            }
        }
        failed = false;
        return reporter.reason ?? 'passed';
    } finally {
        clearInterval(reporter.timer);
        await closeVitest(vitest, failed);
    }
}

// ---------------------------------------------------------------------------
// Main

async function readStdin() {
    const chunks = [];
    for await (const chunk of process.stdin) chunks.push(chunk);
    return Buffer.concat(chunks).toString('utf8');
}

async function main() {
    const request = JSON.parse(await readStdin());
    const { module: vitestNode, version } = await loadVitest(request.root);
    send({ type: 'hello', protocol: PROTOCOL_VERSION, vitestVersion: version, nodeVersion: process.version });
    let reason;
    if (request.mode === 'discover') {
        reason = await discover(vitestNode, request);
    } else if (request.mode === 'run') {
        reason = await run(vitestNode, request, version);
    } else {
        throw new Error(`Unknown mode "${request.mode}"`);
    }
    // Only after Vitest has closed: an error from the global teardown still fails the
    // request (as "fatal" instead of "end").
    send({ type: 'end', reason });
}

main().then(
    () => exit(0),
    (error) => {
        send({ type: 'fatal', error: serializeError(error) });
        return exit(1);
    },
);
