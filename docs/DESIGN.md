# Design: a VSTest adapter for Vitest

Status: implemented in the first version, except where a section says "later".

## Goal

Run the Vitest tests of a JavaScript/TypeScript project from Visual Studio's Test
Explorer and from `dotnet test`, with one result per Vitest test, correct names,
per-test output, and the speed of `npx vitest run`.

## What goes wrong with Visual Studio's built-in Vitest support

Visual Studio 18 ships Vitest support for `.esproj` projects
(`Common7\IDE\Extensions\Microsoft\JavaScript\TestFrameworks\`). On a project with
117 files and 5,880 tests it shows these faults:

| Fault | Cause in the built-in scripts | What this adapter does instead |
|---|---|---|
| Nested `describe` blocks are flattened or shown as tests | `find_tests` walks only file → top-level suite → its direct tasks | Walks the whole Vitest task tree, any depth |
| Tests with the same name are merged (5,872 of 5,881 listed) | Results are matched by searching `"<suite> <test>"` | Each test gets a unique, deterministic fully qualified name (FQN); duplicates get a ` [2]`, ` [3]` suffix |
| Names containing `"` never match | The C# side strips `"` | Names are passed as JSON and never rewritten |
| Every result carries all output of the whole run | stdout/stderr are hooked globally and never cleared | Vitest's `onUserConsoleLog` gives the `taskId` of every console call; output is attached to that test only |
| 7 minutes instead of 22 s | One Node process and one `startVitest` per test file | One Node process and one Vitest run for all selected tests |
| The run stops before the last file and never finishes | Results go through stdout together with everything else, and the process exits without waiting for stdout to drain | Protocol lines are marked and flushed before exit; the C# side has timeouts and always reports every requested test |

## Architecture

```
Visual Studio / dotnet test
        │  VSTest (testhost of the tiny .NET test project)
        ▼
Bennedik.VitestAdapter.TestAdapter.dll   (C#, ITestDiscoverer + ITestExecutor)
        │  starts:  node runner.mjs   (request as JSON on stdin)
        │  reads:   stdout lines "@@vitest-adapter@@ {json}"
        ▼
runner.mjs  ──imports──▶  <project>/node_modules/vitest/node   (the project's own Vitest)
```

### Opting in: the marker file

The user creates a tiny .NET test project, references the NuGet package and
`Microsoft.NET.Test.Sdk`, and sets one property:

```xml
<VitestRoot>..\CanvasChessboard</VitestRoot>
```

The package's MSBuild targets write `<TargetName>.vitest.json` next to the built
dll, with the absolute root and optional settings (`VitestConfig`, `VitestNodePath`,
`VitestTimeout`). The discoverer and executor handle a `.dll` source only if that
marker exists; every other test dll is ignored. No marker, no Node process.

The package also adds the project's test files (`**/*.test.*`, `**/*.spec.*`, without
`node_modules`) as compile inputs and Visual Studio up-to-date-check inputs, so a
changed test file makes the next build rewrite the dll, and Visual Studio then runs
discovery again. The up-to-date-check inputs are in the default set, which compares
them with the built assembly; a named set without outputs would never be checked.
Set `VitestTrackTestFiles=false` to turn this off.

### The Node runner

`runner.mjs` ships inside the adapter dll as an embedded resource and is written to a
per-version folder under the temp directory when needed. It:

1. Resolves `vitest/node` from the project root (`createRequire(<root>/package.json)`),
   so the project's own Vitest version is used. Minimum: Vitest 4.0 (needs the
   reporter API with `onTestCaseResult` and `TestSpecification`). Version
   differences are handled in the runner: `standalone()` (4.1+) or `init()` (4.0),
   per-file filters (4.1+) or one run per selected file with a global name pattern
   (4.0), and how a full name is joined for the name filter (see below). With no
   test files, `start()` throws after ending the run even with `passWithNoTests`; the
   runner ignores exactly that error.
2. Creates Vitest with `watch: false`, `includeTaskLocation: true`, coverage off,
   `passWithNoTests`, and only its own reporter. Vitest's own log output is sent to
   stderr, so stdout carries only protocol lines.
3. **discover**: `vitest.collect(filters, { staticParse: false })` (imports the test
   files in collect-only mode, does not run tests). Vitest 5 would otherwise parse the
   files statically: tests created in loops or with `test.each` would keep their
   template names, and a file that fails to load would still list its tests. Vitest 4
   ignores the option. Emits one `test` message per test.
4. **run**: either all tests (`vitest.start()`), or `globTestSpecifications()`
   restricted to the requested files; for a file where only some tests are
   requested, the specification gets a `testNamePattern` that matches exactly the
   requested full names (and `testIds`, see below). One `runTestSpecifications` call
   for everything.
5. Streams `start` messages (`onTestCaseReady`) and `result` messages. A result is
   held for up to 1 s, or until its file ends (`onTestModuleEnd`), because console
   output is delivered asynchronously and must be attached to the right result. It
   is not held until the file ends: if a later test of the file hangs and the run is
   stopped, the results that were already known must not be lost. Console output that
   arrives after its test's result is logged separately.
6. Closes Vitest, which runs the global teardown. It first sends `closing` with its
   deadline: Vitest's `teardownTimeout` (default 10 s) plus 5 s. Only then does it send
   `end`, so an error from the teardown can still fail the request (`fatal` instead of
   `end`). Then it waits until stdout is flushed and exits.

### Test identity

For each test file, in collection order:

```
FQN = <file relative to root, forward slashes> > <describe> > … > <test title>
```

If that string was already used in the file, ` [2]`, ` [3]`, … is appended until it
is unique. The FQN is computed in one place (the runner) for discovery and for runs,
over the full task tree of the file (tests filtered out of a run stay in the tree as
skipped), so both sides always compute the same names. It does not contain line
numbers, so editing other code in the file does not change a test's identity, and
Test Explorer keeps its history. Separators inside titles (`>`, `::`, quotes) cannot
cause collisions because uniqueness is enforced by the suffix, not by the format.

TestCase fields:

| Field | Value |
|---|---|
| `FullyQualifiedName` | the FQN above |
| `DisplayName` | the test title (as Vitest formats it, e.g. for `it.each`) |
| `CodeFilePath`, `LineNumber` | from Vitest's task location (navigation) |
| `TestCase.Hierarchy` | `[null, <relative file>, <describe path joined by " > ">, <title>]`; tests outside a `describe` use the file name as the class level |
| Traits | `Tag` for each Vitest 4.1 tag |
| `Vitest.Names` (custom) | describe path and title, used to build the name filter |
| `Vitest.Id`, `Vitest.Ambiguous` (custom) | Vitest's task id at discovery, and whether another test of the file has the same full name |

### Selecting tests for a run

`RunTests(IEnumerable<TestCase>)` groups the selected tests by file. The runner
builds, per file, `^(?:<name 1>|<name 2>|…)$` from the escaped full names (Vitest
matches `testNamePattern` against the full name: describe path and title joined by
spaces on Vitest 4, by `" > "` on Vitest 5). The runner joins names the same way
wherever it compares them: in the pattern, when it checks which tests share a full
name, and when it decides whether a skipped result was requested. Names
that are unique in the file select exactly one test, and keep working when other code
in the file changes.

When a selected test shares its full name with another test of the file (identical
titles, or names that join to the same string), the name pattern would run all of
them. For such a file the request also carries the Vitest task ids of the selected
tests from discovery; Vitest 4.1+ runs only tests that match a name **and** an id. If
the file changed since discovery and an id now points to a different test, that test
does not match the name, so nothing extra runs and the selected test is reported as
not found (rediscover). Vitest 4.0 has neither per-file filter, only a global
`testNamePattern` (`setGlobalTestNamePattern`). The runner then starts one Vitest run
per file that selects tests by name, with that file's pattern, and one run for the
files that run whole, without a pattern, so no pattern selects tests in another file;
the request ends once, after the last run. On 4.0 tests with the same name in one file
still run together. In every case results are mapped back by FQN and only requested
FQNs are recorded.

Selecting `(Vitest errors)` runs all tests: unhandled errors belong to no file, and
only a full run can show they are gone. Selecting a `(suite error)` or `(file error)`
test runs its whole file.

`RunTests(IEnumerable<string> sources)` (`dotnet test`, "run all") runs everything
without a discovery pass and creates TestCases from the result messages. With a
`--filter`, it discovers first, applies the filter, and runs the matches.

### Reporting

- `RecordStart` when the runner reports `start`; `RecordResult` with outcome,
  duration, error message (including Vitest's diff), stack trace, and the test's own
  stdout/stderr as `StandardOutCategory` / `StandardErrorCategory` messages.
- Stack frames from Vitest's source-mapped `stacks` are written as
  `at <function> in <file>:line <n>`, the form Test Explorer turns into links.
- A failing `beforeAll` / suite error: tests of that suite that Vitest skipped
  because of it are reported as failed with the suite's error. Tests skipped on
  purpose (`it.skip`, `it.todo`, filtered out, or `ctx.skip()` while running) stay
  skipped and never take over a suite's error.
- Errors of a suite or file that no test result carries (a failing `afterAll` after
  passing tests, a hook of a `describe` without tests, a `describe` callback that
  throws) become a failed synthetic test `<file> > <describe path> > (suite error)` or
  `<file> > (file error)`. Every suite and file gets that name when FQNs are computed,
  after the tests and in the same namespace, so it gets a ` [n]` suffix if a real test
  or another suite already has it, and the suffix does not depend on which suites
  fail. It is recorded even in a run of selected tests that did not include it, so the
  failure cannot hide behind passing tests.
- A file that cannot be loaded (syntax error, import error) becomes a synthetic test
  `<file> > (file failed to load)` in discovery and in runs, so it is visible and
  fails `dotnet test`.
- Vitest's unhandled errors become a failed synthetic test `(Vitest errors)`. The
  errors of all Vitest runs of one request (Vitest 4.0 may need several) are collected
  and recorded as one result, together with the reason when the run broke off.
- A global teardown that throws is reported as Vitest itself does: Vitest 4.0 rejects
  `close()` and its CLI fails, so the adapter fails the run (`(Vitest errors)`), also
  when the rejection carries no error (`throw null`); Vitest 4.1 only logs it and
  passes, so the adapter logs a warning. A teardown still running at the deadline ends
  the request with a warning (raise `teardownTimeout` if it needs longer); Vitest's CLI
  would wait for it.

### Never hang

- Cancellation (`Cancel()`): the Node process tree is killed. Cancellation and all
  deadlines below are checked on every loop pass, also while the process keeps
  writing ordinary output.
- After the runner's `end` message the process gets 10 s to exit, then it is killed.
- While Vitest closes, the inactivity timeout is replaced by the announced close
  deadline plus those 10 s, enforced by the adapter itself (a synchronous teardown
  blocks the runner's own timer), also with `VitestTimeout` 0. The runner waits until
  `closing` is written before it closes Vitest (pipe writes are asynchronous on Linux
  and macOS). A process stopped there fails the run with a result that names the
  closing phase (global teardown). The deadline is capped at the longest delay a Node timer accepts (about 24.8
  days), so a huge or infinite `teardownTimeout` cannot overflow it.
- Inactivity timeout: if no protocol message arrives for `VitestTimeout` seconds
  (default 300), the run is stopped. This catches a test stuck in a synchronous loop,
  which Vitest's own `testTimeout` cannot interrupt. `0` disables it.
- Every requested test that has no result when the process is gone is reported:
  - **Failed** with "Vitest did not report a result (process exited / timed out)"
    when the run broke off or the runner reported a fatal error (also one that
    follows the `end` message, as when a global setup fails), so CI cannot pass
    silently;
  - **NotFound** when the run completed normally but the test does not exist any
    more (renamed or deleted since discovery).
- A broken run that no failed result shows (a run of everything, or a fatal error
  after every selected test had passed) is recorded as a failed `(Vitest errors)`.
- After the process has exited, everything it wrote is read and recorded, however
  slowly Visual Studio takes the results. Only while something else (a child process)
  still holds stdout open does the adapter stop reading: after 3 s without output, or
  30 s in all.

## Supported versions

- Vitest 4.0 or later (developed against 4.1, checked with 4.0.0, 4.1.12 and 5.1.2). Older versions
  fail with a clear message naming the installed version. On 4.0, selecting one of
  several tests with the same name runs all of them (only the selected result is
  reported).
- Node.js in a version the installed Vitest supports (Vitest 4: 20 or later; Vitest 5:
  22.12 or later).
- Test project: any .NET 8+ target framework with `Microsoft.NET.Test.Sdk`
  (VSTest). Visual Studio 18 (2022 should work too).

## Later

- Debugging (attach Visual Studio's JavaScript debugger to Node).
- A test stuck in a synchronous loop blocks Vitest's worker before it reports
  anything, so the tests of that file that finished before it are reported as failed
  ("no result") when the timeout stops the run. Only Vitest itself could change that.
- Vitest projects/workspaces (`test.projects`): the FQN would gain a project prefix.
- Browser mode, typecheck mode.
- Jest/Jasmine.
- Microsoft.Testing.Platform (MTP) runner mode, in addition to VSTest.
