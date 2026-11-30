using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Skills;
using ModelContextProtocol.Protocol;
using Shouldly;

namespace RoselineMCP.Tests.Protocol;

#pragma warning disable MCPEXP005 // the Skills extension (SEP-2640) is experimental in the C# SDK

/// <summary>
/// The bundled Agent Skills are served over MCP (SEP-2640) and the server instructions point at
/// them, so a client without native skills support can still <c>resources/read</c> the URI.
/// </summary>
public class SkillsProtocolTests : McpProtocolTestBase
{
    private const string EditLoopUri = "skill://roseline-edit-loop/SKILL.md";

    [Fact]
    public async Task Server_Advertises_And_Lists_The_Edit_Loop_Skill()
    {
        Client.ServerCapabilities.SupportsSkills().ShouldBeTrue();

        var listing = await Client.ListSkillsAsync(cancellationToken: TestContext.Current.CancellationToken);

        listing.Select(s => s.Uri).ShouldContain(EditLoopUri);
    }

    [Fact]
    public async Task Edit_Loop_Skill_Is_Readable_As_A_Plain_Resource()
    {
        var result = await Client.ReadResourceAsync(EditLoopUri, cancellationToken: TestContext.Current.CancellationToken);

        var text = result.Contents.OfType<TextResourceContents>().Single().Text;
        text.ShouldStartWith("---\nname: roseline-edit-loop\n");
    }

    [Fact]
    public async Task Instructions_Point_At_Every_Bundled_Skill()
    {
        var listing = await Client.ListSkillsAsync(cancellationToken: TestContext.Current.CancellationToken);

        listing.ShouldNotBeEmpty();
        foreach (var skill in listing)
        {
            RoselineToolGuidance.Instructions.ShouldContain(skill.Uri);
        }
    }
}
