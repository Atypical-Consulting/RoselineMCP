using RoselineMCP.Guard;
using Shouldly;

namespace RoselineMCP.Tests.Services;

public class SteerClientTests
{
    private static string Envelope(string tool, string input, string session = "s1") =>
        $$"""{"hook_event_name":"PreToolUse","session_id":"{{session}}","tool_name":"{{tool}}","tool_input":{{input}}}""";

    private static string State() => Directory.CreateTempSubdirectory("steer").FullName;

    [Theory]
    [InlineData("Read", """{"file_path":"/r/A.cs"}""")]
    [InlineData("Grep", """{"pattern":"Foo","glob":"*.cs"}""")]
    [InlineData("Grep", """{"pattern":"Foo","type":"cs"}""")]
    [InlineData("Bash", """{"command":"grep -rn Foo --include=*.cs ."}""")]
    [InlineData("Bash", """{"command":"cd src && sed -n 1,20p Services/A.cs"}""")]
    public void A_Raw_Text_Dig_Into_CSharp_Is_Denied_Every_Time(string tool, string input)
    {
        var state = State();
        SteerClient.Decide(Envelope(tool, input), state).ShouldNotBeNull().ShouldContain("find_references");
        SteerClient.Decide(Envelope(tool, input), state).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Read", """{"file_path":"/r/README.md"}""")]
    [InlineData("Grep", """{"pattern":"Foo","glob":"*.md"}""")]
    [InlineData("Bash", """{"command":"dotnet test"}""")]
    [InlineData("Bash", """{"command":"git diff -- A.cs"}""")]
    [InlineData("Bash", """{"command":"ROSELINE_RAW=1 grep -rn Foo --include=*.cs ."}""")]
    [InlineData("Write", """{"file_path":"/r/New.cs","content":"class New {}"}""")]
    public void Everything_Else_Passes(string tool, string input) =>
        SteerClient.Decide(Envelope(tool, input), State()).ShouldBeNull();

    [Fact]
    public void An_Edit_Of_CSharp_Is_Denied_Once_Per_Session()
    {
        var state = State();
        const string edit = """{"file_path":"/r/A.cs","old_string":"a","new_string":"b"}""";

        SteerClient.Decide(Envelope("Edit", edit), state).ShouldNotBeNull().ShouldContain("edit_member");
        SteerClient.Decide(Envelope("Edit", edit), state).ShouldBeNull();
        SteerClient.Decide(Envelope("Edit", edit, session: "s2"), state).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"hook_event_name":"PostToolUse","tool_name":"Read","tool_input":{"file_path":"/r/A.cs"}}""")]
    public void An_Unreadable_Or_Foreign_Envelope_Is_Silence(string payload)
    {
        var stdout = new StringWriter();
        SteerClient.Run(new StringReader(payload), stdout, State()).ShouldBe(0);
        stdout.ToString().ShouldBeEmpty();
    }

    [Fact]
    public void PrintHook_Wires_The_Steer_Verb_As_PreToolUse()
    {
        var stdout = new StringWriter();
        SteerClient.PrintHook(stdout).ShouldBe(0);
        stdout.ToString().ShouldContain("PreToolUse");
        stdout.ToString().ShouldContain("steer");
        stdout.ToString().ShouldNotContain("guard");
    }
}
