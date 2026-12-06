// Node side of the Vitest VSTest adapter.
//
// Usage: node runner.mjs   (request as JSON on stdin)
//
// Request:
//   { "mode": "discover" | "run",
//     "root": "<absolute project root>",
//     "config": "<optional vitest config path>",
//     "files": null | [ { "file": "<absolute path>", "names": null | [ ["describe", "title"], ... ] } ] }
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
const CLOSE_TIMEOUT_MS = 5000;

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
    for (const test of module.children.allTests()) {
        const base = [rel, ...namePath(test)].join(' > ');
        let fqn = base;
        for (let n = 2; used.has(fqn); n++) fqn = `${base} [${n}]`;
        used.add(fqn);
        byId.set(test.id, fqn);
    }
    return byId;
}

function testInfo(test, fqn) {
    return {
        fqn,
        id: test.id,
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

async function closeVitest(vitest) {
    if (!vitest) return;
    let timer;
    await Promise.race([
        vitest.close().catch(() => {}),
        new Promise((resolve) => { timer = setTimeout(resolve, CLOSE_TIMEOUT_MS); }),
    ]);
    clearTimeout(timer);
}

function normalizePath(file) {
    return path.resolve(file).replace(/\\/g, '/').toLowerCase();
}

function escapeRegExp(text) {
    return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

// ---------------------------------------------------------------------------
// Discovery

async function discover(vitestNode, request) {
    const reporter = {};
    const vitest = await createVitestInstance(vitestNode, request, reporter);
    try {
        const filters = request.files ? request.files.map((f) => f.file) : [];
        const result = await vitest.collect(filters);
        for (const module of result.testModules) {
            const fqns = computeFqns(module);
            for (const test of module.children.allTests()) {
                send({ type: 'test', test: testInfo(test, fqns.get(test.id)) });
            }
            const errors = module.errors();
            if (errors.length > 0) {
                send({ type: 'moduleError', module: moduleInfo(module), errors: errors.map(serializeError) });
            }
        }
        for (const error of result.unhandledErrors ?? []) {
            send({ type: 'log', level: 'error', message: `Vitest error during discovery: ${error?.stack ?? error?.message ?? error}` });
        }
        send({ type: 'end', reason: 'passed' });
    } finally {
        await closeVitest(vitest);
    }
}

// ---------------------------------------------------------------------------
// Run

class AdapterReporter {
    constructor() {
        this.fqnsByModule = new Map();   // moduleId -> Map(testId -> fqn)
        this.fqnById = new Map();        // testId -> fqn
        this.logsByTask = new Map();     // taskId -> [{type, content}]
        this.pending = new Map();        // moduleId -> [TestCase]
        this.reported = new Set();       // testId
        this.patterns = new Map();       // normalized moduleId -> RegExp (partial runs)
        this.erroredModules = new Set(); // moduleId with a reported moduleError
        this.ended = false;
    }

    fqnsFor(module) {
        let fqns = this.fqnsByModule.get(module.moduleId);
        if (!fqns) {
            fqns = computeFqns(module);
            this.fqnsByModule.set(module.moduleId, fqns);
            for (const [id, fqn] of fqns) this.fqnById.set(id, fqn);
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
        const fqn = this.fqnsFor(test.module).get(test.id);
        send({ type: 'start', test: testInfo(test, fqn) });
    }

    onTestCaseResult(test) {
        let list = this.pending.get(test.module.moduleId);
        if (!list) this.pending.set(test.module.moduleId, list = []);
        list.push(test);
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

    /** Errors of the module and of the suites above a test, outermost first. */
    ancestorErrors(test) {
        const errors = [];
        for (let p = test.parent; p; p = p.type === 'module' ? null : p.parent) {
            if (typeof p.errors === 'function') errors.unshift(...p.errors());
        }
        return errors;
    }

    isRequested(test) {
        const pattern = this.patterns.get(normalizePath(test.module.moduleId));
        if (!pattern) return true;
        return pattern.test(namePath(test).join(' '));
    }

    flushModule(module) {
        const fqns = this.fqnsFor(module);
        const finished = this.pending.get(module.moduleId) ?? [];
        this.pending.delete(module.moduleId);

        // Tests without onTestCaseResult (e.g. a suite failed in beforeAll) still
        // need a result: take every test of the module that was not reported yet.
        const tests = [...finished];
        for (const test of module.children.allTests()) {
            if (!finished.includes(test)) tests.push(test);
        }

        for (const test of tests) {
            if (this.reported.has(test.id)) continue;
            const result = test.result();
            if (result.state === 'pending') continue;
            if (result.state === 'skipped' && !this.isRequested(test)) {
                this.reported.add(test.id);
                continue;
            }
            this.reported.add(test.id);
            this.emitResult(test, fqns.get(test.id), result);
        }

        const moduleErrors = module.errors();
        if (moduleErrors.length > 0 && !this.erroredModules.has(module.moduleId)
            && [...module.children.allTests()].length === 0) {
            this.erroredModules.add(module.moduleId);
            send({ type: 'moduleError', module: moduleInfo(module), errors: moduleErrors.map(serializeError) });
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

    emitResult(test, fqn, result) {
        let outcome = result.state;             // passed | failed | skipped
        let errors = (result.errors ?? []).map(serializeError);
        if (outcome === 'skipped') {
            const inherited = this.ancestorErrors(test);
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
            test: testInfo(test, fqn),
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
        const orphanLogs = [...this.logsByTask.values()].flat();
        if (orphanLogs.length > 0) send({ type: 'output', module: null, output: orphanLogs });
        this.logsByTask.clear();
        if (unhandledErrors && unhandledErrors.length > 0) {
            send({ type: 'unhandledErrors', errors: unhandledErrors.map(serializeError) });
        }
        this.ended = true;
        send({ type: 'end', reason });
    }
}

async function run(vitestNode, request) {
    const reporter = new AdapterReporter();
    const vitest = await createVitestInstance(vitestNode, request, reporter);
    try {
        if (!request.files) {
            await vitest.start();
        } else {
            const wanted = new Map();
            for (const entry of request.files) {
                wanted.set(normalizePath(entry.file), entry);
            }
            const all = await vitest.globTestSpecifications();
            const specs = [];
            const found = new Set();
            for (const spec of all) {
                const key = normalizePath(spec.moduleId);
                const entry = wanted.get(key);
                if (!entry) continue;
                found.add(key);
                if (entry.names && entry.names.length > 0) {
                    const alternatives = entry.names.map((names) => escapeRegExp(names.join(' ')));
                    const pattern = new RegExp(`^(?:${alternatives.join('|')})$`);
                    spec.testNamePattern = pattern;
                    reporter.patterns.set(key, pattern);
                }
                specs.push(spec);
            }
            for (const [key, entry] of wanted) {
                if (!found.has(key)) {
                    send({ type: 'log', level: 'warning', message: `Not a Vitest test file of this project (any more): ${entry.file}` });
                }
            }
            if (specs.length > 0) {
                await vitest.standalone();
                await vitest.runTestSpecifications(specs, false);
            }
        }
        if (!reporter.ended) send({ type: 'end', reason: 'passed' });
    } finally {
        await closeVitest(vitest);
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
    if (request.mode === 'discover') {
        await discover(vitestNode, request);
    } else if (request.mode === 'run') {
        await run(vitestNode, request);
    } else {
        throw new Error(`Unknown mode "${request.mode}"`);
    }
}

main().then(
    () => exit(0),
    (error) => {
        send({ type: 'fatal', error: serializeError(error) });
        return exit(1);
    },
);
