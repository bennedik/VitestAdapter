using Microsoft.VisualStudio.TestPlatform.ObjectModel;
using TestResult = Microsoft.VisualStudio.TestPlatform.ObjectModel.TestResult;

namespace Bennedik.VitestAdapter.Tests;

[TestClass]
public sealed class ProtocolTests
{
    [TestMethod]
    public void ParsesAMarkedLine()
    {
        var message = Protocol.TryParse("""@@vitest-adapter@@ {"type":"result","outcome":"passed","durationMs":1.5,"test":{"fqn":"a > b","names":["b"]}}""");

        Assert.IsNotNull(message);
        Assert.AreEqual("result", message.Type);
        Assert.AreEqual(1.5, message.DurationMs);
        Assert.AreEqual("a > b", message.Test!.Fqn);
    }

    [TestMethod]
    public void FindsTheMarkerAfterOtherOutputWithoutNewline()
    {
        var message = Protocol.TryParse("""progress...@@vitest-adapter@@ {"type":"end","reason":"passed"}""");

        Assert.AreEqual("end", message?.Type);
    }

    [TestMethod]
    public void IgnoresOtherLines()
    {
        Assert.IsNull(Protocol.TryParse("The `css.devSourcemap` option is deprecated."));
    }
}

[TestClass]
public sealed class ResultFactoryTests
{
    [TestMethod]
    public void WritesFramesInTheFormTestExplorerLinks()
    {
        var stack = ResultFactory.FormatStacks([new ErrorInfo
        {
            Message = "boom",
            Frames = [new StackFrameInfo { Method = "check", File = "C:/project/test/a.test.js", Line = 12, Column = 5 }, new StackFrameInfo { File = "file:///C:/project/src/b.js", Line = 3 }],
        }]);

        var expected = string.Join(Environment.NewLine,
            $"   at check in {Path.GetFullPath("C:/project/test/a.test.js")}:line 12",
            $"   at <anonymous> in {Path.GetFullPath("C:/project/src/b.js")}:line 3");
        Assert.AreEqual(expected, stack);
    }

    [TestMethod]
    public void FallsBackToTheRawStackWithoutItsMessageLines()
    {
        var stack = ResultFactory.FormatStacks([new ErrorInfo { Message = "x", Stack = "Error: x\nsecond line\n    at f (a.js:1:2)\n    at g (b.js:3:4)" }]);

        Assert.AreEqual("    at f (a.js:1:2)" + Environment.NewLine + "    at g (b.js:3:4)", stack);
    }

    [TestMethod]
    public void IncludesErrorNameAndDiff()
    {
        var text = ResultFactory.FormatMessages([new ErrorInfo { Name = "AssertionError", Message = "expected 1 to be 2", Diff = "- Expected\n+ Received\n" }]);

        StringAssert.StartsWith(text, "AssertionError: expected 1 to be 2");
        StringAssert.Contains(text, "+ Received");
    }

    [TestMethod]
    public void AttachesOnlyTheGivenOutput()
    {
        var result = ResultFactory.Create(FakeRunner.TestCase("t", "t"), new RunnerMessage
        {
            Outcome = "passed",
            DurationMs = 12,
            Output = [new OutputEntry { Type = "stdout", Content = "a\n" }, new OutputEntry { Type = "stderr", Content = "b\n" }, new OutputEntry { Type = "stdout", Content = "c\n" }],
        });

        Assert.AreEqual(TestOutcome.Passed, result.Outcome);
        Assert.AreEqual(TimeSpan.FromMilliseconds(12), result.Duration);
        Assert.AreEqual("a\nc\n", result.Messages.Single(m => m.Category == TestResultMessage.StandardOutCategory).Text);
        Assert.AreEqual("b\n", result.Messages.Single(m => m.Category == TestResultMessage.StandardErrorCategory).Text);
    }
}

[TestClass]
public sealed class TestCaseFactoryTests
{
    [TestMethod]
    public void BuildsHierarchyAndNavigationData()
    {
        var testCase = TestCaseFactory.Create(new TestInfo
        {
            Fqn = "test/a.test.js > outer > inner > works",
            File = "C:/project/test/a.test.js",
            RelativeFile = "test/a.test.js",
            Names = ["outer", "inner", "works"],
            Line = 7,
            Tags = ["slow"],
        }, "C:/out/Tests.dll");

        Assert.AreEqual("works", testCase.DisplayName);
        Assert.AreEqual(Path.GetFullPath("C:/project/test/a.test.js"), testCase.CodeFilePath);
        Assert.AreEqual(7, testCase.LineNumber);
        CollectionAssert.AreEqual(new[] { null, "test/a.test.js", "outer > inner", "works" }, (string?[])testCase.GetPropertyValue(VitestProperties.Hierarchy)!);
        Assert.AreEqual("slow", testCase.Traits.Single(t => t.Name == "Tag").Value);
    }

    [TestMethod]
    public void TopLevelTestsUseTheFileNameAsClass()
    {
        var testCase = TestCaseFactory.Create(new TestInfo { Fqn = "test/a.test.js > works", File = "C:/p/test/a.test.js", RelativeFile = "test/a.test.js", Names = ["works"] }, "x.dll");

        Assert.AreEqual("a.test.js", ((string?[])testCase.GetPropertyValue(VitestProperties.Hierarchy)!)[2]);
    }

    [TestMethod]
    public void DuplicatesKeepTheirNumberInTheDisplayName()
    {
        var testCase = TestCaseFactory.Create(new TestInfo { Fqn = "a.test.js > same [2]", File = "C:/p/a.test.js", RelativeFile = "a.test.js", Names = ["same"] }, "x.dll");

        Assert.AreEqual("same [2]", testCase.DisplayName);
    }

    [TestMethod]
    public void DistinctFqnsGiveDistinctIds()
    {
        TestCase Make(string fqn) => TestCaseFactory.Create(new TestInfo { Fqn = fqn, File = "C:/p/a.test.js", RelativeFile = "a.test.js", Names = ["same"] }, "x.dll");

        Assert.AreNotEqual(Make("a.test.js > same").Id, Make("a.test.js > same [2]").Id);
        Assert.AreEqual(Make("a.test.js > same").Id, Make("a.test.js > same").Id);
    }
}

[TestClass]
public sealed class AdapterSettingsTests
{
    [TestMethod]
    public void ADllWithoutMarkerIsNotAVitestSource()
    {
        Assert.IsNull(AdapterSettings.TryLoad(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".dll")));
    }

    [TestMethod]
    public void ReadsTheMarkerWrittenByMSBuild()
    {
        var source = Fixture.CreateSource("C:/project/js", timeoutSeconds: 42);
        File.WriteAllText(AdapterSettings.MarkerPathFor(source),
            """{ "root": "C:/project/js/", "config": "vitest.ci.config.js", "nodePath": "", "timeoutSeconds": "42" }""");

        var settings = AdapterSettings.TryLoad(source)!;

        Assert.AreEqual(Path.GetFullPath("C:/project/js/"), settings.Root);
        Assert.AreEqual(Path.GetFullPath("C:/project/js/vitest.ci.config.js"), settings.Config);
        Assert.IsNull(settings.NodePath);
        Assert.AreEqual(42, settings.TimeoutSeconds);
    }
}

[TestClass]
public sealed class RunRequestTests
{
    [TestMethod]
    public void SelectsTestsByNamePerFile()
    {
        var a = FakeRunner.TestCase("test/a.test.js > d > one", "d", "one");
        var b = FakeRunner.TestCase("test/a.test.js > two", "two");
        var session = new RunSession("x.dll", FakeRunner.Settings(), new RecordingHandle(), [a, b], null);

        var request = session.BuildRequest();

        var file = request.Files!.Single();
        Assert.AreEqual(Path.GetFullPath("C:/project/test/a.test.js"), file.File);
        Assert.HasCount(2, file.Names!);
    }

    [TestMethod]
    public void RunsTheWholeFileForAFileThatFailedToLoad()
    {
        var loadError = TestCaseFactory.CreateLoadError(new ModuleInfo { File = "C:/project/test/a.test.js", RelativeFile = "test/a.test.js" }, "x.dll");
        var session = new RunSession("x.dll", FakeRunner.Settings(), new RecordingHandle(), [loadError, FakeRunner.TestCase("test/a.test.js > two", "two")], null);

        Assert.IsNull(session.BuildRequest().Files!.Single().Names);
    }

    [TestMethod]
    public void RerunningVitestErrorsRunsEverything()
    {
        var session = new RunSession("x.dll", FakeRunner.Settings(), new RecordingHandle(),
            [TestCaseFactory.CreateRunErrors("x.dll"), FakeRunner.TestCase("test/a.test.js > two", "two")], null);

        Assert.IsNull(session.BuildRequest().Files, "Unhandled errors belong to no file; only a full run can show they are gone.");
    }

    [TestMethod]
    public void TestsWithTheSameNameAreSelectedByIdToo()
    {
        static TestCase WithId(TestCase testCase, string id, bool ambiguous)
        {
            testCase.SetPropertyValue(VitestProperties.Id, id);
            testCase.SetPropertyValue(VitestProperties.Ambiguous, ambiguous);
            return testCase;
        }

        var duplicate = WithId(FakeRunner.TestCase("test/a.test.js > same [2]", "same"), "f_1", ambiguous: true);
        var other = WithId(FakeRunner.TestCase("test/a.test.js > other", "other"), "f_2", ambiguous: false);
        var unique = WithId(FakeRunner.TestCase("test/a.test.js > other", "other"), "f_2", ambiguous: false);

        var withDuplicate = new RunSession("x.dll", FakeRunner.Settings(), new RecordingHandle(), [duplicate, other], null).BuildRequest().Files!.Single();
        var withoutDuplicate = new RunSession("x.dll", FakeRunner.Settings(), new RecordingHandle(), [unique], null).BuildRequest().Files!.Single();

        CollectionAssert.AreEquivalent(new[] { "f_1", "f_2" }, withDuplicate.Ids);
        Assert.IsNull(withoutDuplicate.Ids, "Unique names select by name only, which survives edits to the file.");
    }
}
