# Vitest adapter for VSTest

Run your [Vitest](https://vitest.dev) tests in Visual Studio's **Test Explorer** and with
**`dotnet test`**, one result per test, at the speed of `npx vitest run`.

This is a community project. It is not made or endorsed by Microsoft or the Vitest team.

## Why

Visual Studio has built-in Vitest support for `.esproj` projects, but on a real project
(117 files, 5,880 tests) it:

- merges tests with the same name and loses tests whose names contain `"`,
- flattens nested `describe` blocks,
- attaches the console output of the whole run to every test,
- starts one Node process per test file (7 minutes instead of 22 seconds),
- and sometimes never finishes the run.

This adapter runs all selected tests in **one** Vitest run through Vitest's own Node API
and streams each result to Test Explorer as it finishes. On that project, `dotnet test`
runs all 5,880 tests in about 25 s, against 22 s for `npx vitest run`. See
[docs/DESIGN.md](https://github.com/bennedik/VitestAdapter/blob/main/docs/DESIGN.md) for how it works.

## Requirements

- Vitest **4.0 or later** (checked up to 5.1.2), installed in the JavaScript project
  (`npm install -D vitest`). 4.1 or later is recommended: on 4.0, running one of several tests with the same name
  runs all of them.
- Node.js on `PATH` (or set `VitestNodePath`), in a version the installed Vitest
  release supports (`engines.node` in its `package.json`).
- A .NET SDK (8 or later) to build the small test project below.
- Visual Studio 18 (2022 should work too), or any `dotnet test` / `vstest.console` run.

## Setup

Add a tiny .NET test project next to your JavaScript project. It contains no code; it
only tells VSTest where the Vitest project is:

```xml
<!-- MyApp.VitestTests/MyApp.VitestTests.csproj -->
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <!-- The folder with package.json and the Vitest config, relative to this file. -->
    <VitestRoot>..\MyApp</VitestRoot>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="18.0.1" />
    <PackageReference Include="Bennedik.VitestAdapter" Version="0.1.0" />
  </ItemGroup>

</Project>
```

Add it to your solution, build, and the Vitest tests appear in Test Explorer. From the
command line:

```powershell
dotnet test MyApp.VitestTests
```

If the JavaScript project is an `.esproj` that uses Visual Studio's built-in Vitest support
(`<JavaScriptTestFramework>Vitest</JavaScriptTestFramework>`), remove that property (and
`JavaScriptTestRoot`), or every test shows up twice.

### Settings

All are MSBuild properties of the test project.

| Property | Default | Meaning |
|---|---|---|
| `VitestRoot` | (required) | The JavaScript project folder, relative to the test project. |
| `VitestConfig` | Vitest's own lookup | A Vitest config file, relative to `VitestRoot`. |
| `VitestNodePath` | `node` on `PATH` | Full path of `node.exe`. |
| `VitestTimeout` | `300` | Seconds without any word from Vitest before a run is stopped (a test stuck in a synchronous loop). `0` = never. |
| `VitestTrackTestFiles` | `true` | A changed `*.test.*` / `*.spec.*` file rebuilds the test project, so Test Explorer discovers again. |

To track other files than `*.test.*` and `*.spec.*`, define `VitestTestFile` items yourself.

### Filtering with `dotnet test`

```powershell
dotnet test --filter "FullyQualifiedName~test/cart.test.js"
dotnet test --filter "DisplayName~checkout"
dotnet test --filter "Tag=slow"
```

A test's fully qualified name is its file and describe path:
`test/cart.test.js > Cart > adds an item`. Tests with the same name in the same file get
` [2]`, ` [3]`, … appended. Vitest tags (4.1+) become traits named `Tag`.

## What you get

- Every Vitest test once, at any nesting depth, including each `it.each` case.
- Test Explorer groups tests as *file → describe path → test*. Double-click opens the
  test's line.
- Failures show Vitest's message and diff, and a stack trace with clickable lines
  (source-mapped, so TypeScript lines are right).
- Each test shows only its own `console` output.
- A test file that cannot be loaded appears as a failing test `(file failed to load)`.
- A failing `afterAll` (or another suite error that no test carries, such as a hook of a
  `describe` without tests) appears as a failing test `(suite error)` or `(file error)`,
  even when all tests passed. Skipped tests stay skipped.
- Unhandled errors and broken runs appear as a failing test `(Vitest errors)`, so
  `dotnet test` cannot pass silently.
- Cancel works (the Node process tree is stopped), and a run always ends: tests without a
  result are reported as failed (run broke off) or not found (test renamed since
  discovery). A test stuck in a synchronous loop also fails the tests of its file that
  ran before it, because Vitest's blocked worker never reports them.

## Limits

- Debugging tests from Test Explorer is not supported yet.
- Vitest projects/workspaces (`test.projects`), browser mode and typecheck mode are not
  supported yet.
- Discovery runs Vitest in collect mode, which imports every test file; on a large project
  it takes about as long as a test run's import phase (17 s for 5,880 tests). A `dotnet
  test --filter` run discovers first, then runs the matches.
- Developed and tested on Windows. Linux and macOS should work but are untested.
- VSTest only; Microsoft.Testing.Platform is not supported yet.

## Building from source

```powershell
cd tests/fixtures/sample; npm ci; cd ../../..
dotnet build VitestAdapter.slnx
dotnet test tests/Bennedik.VitestAdapter.Tests
dotnet pack src/Bennedik.VitestAdapter -c Release      # -> artifacts/packages
./eng/Test-Sample.ps1                                  # end-to-end check of the package
```

`tests/fixtures/sample` is a small Vitest project with the cases that broke Visual
Studio's built-in support (duplicate names, quotes, `::`, deep nesting, `it.each`, a
failing `beforeAll`, a test file that fails to load, a timeout, a large last file).

## Licence

[MIT](https://github.com/bennedik/VitestAdapter/blob/main/LICENSE)
