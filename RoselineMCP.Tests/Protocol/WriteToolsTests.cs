using System.Text.Json;
using FakeItEasy;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using RoselineMCP.Interfaces;
using RoselineMCP.Models;
using RoselineMCP.Services;
using Shouldly;

namespace RoselineMCP.Tests.Protocol;

/// <summary>
/// Drives the three write tools end-to-end through a real client/server pair: an explicit
/// <c>previewOnly: false</c> writes in one pass without asking the client anything, and is refused
/// when <c>project</c> does not name a checkout in a repository with linked worktrees (#240, #245).
/// </summary>
[Collection(McpProtocolCollection.Name)]
public class WriteToolsTests : IDisposable
{
    /// <summary>Throwaway checkouts built by <see cref="CreateCheckoutFixture"/>, deleted at the end of the test.</summary>
    private readonly List<string> _checkoutFixtures = [];

    public void Dispose()
    {
        foreach (var directory in _checkoutFixtures)
        {
            try
            { Directory.Delete(directory, true); }
            catch { /* ignored */ }
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// The git-metadata shape a <see cref="CreateCheckoutFixture"/> directory is given. Public only
    /// because it appears in a <c>[Theory]</c> parameter, which xUnit requires to be public.
    /// </summary>
    public enum CheckoutShape
    {
        /// <summary>A linked worktree: <c>.git</c> is a FILE holding a <c>gitdir:</c> pointer.</summary>
        LinkedWorktree,

        /// <summary>
        /// The same, but with the solution one directory down — the ordinary repository layout
        /// (<c>/repo/src/App.sln</c> beside <c>/repo/.git</c>), and the only shape that exercises the
        /// predicate's upward walk rather than answering from the target's own directory.
        /// </summary>
        LinkedWorktreeAboveTheSolution,

        /// <summary>A main checkout that has linked worktrees: <c>.git/worktrees/&lt;name&gt;/</c> exists.</summary>
        MainCheckoutWithLinkedWorktrees,

        /// <summary>An ordinary single checkout: <c>.git</c> is a directory with no <c>worktrees/</c>.</summary>
        PlainCheckout,

        /// <summary>No git metadata at all — the walk reaches the filesystem root without finding a <c>.git</c>.</summary>
        NotARepository,
    }

    /// <summary>
    /// A throwaway checkout: one <c>.sln</c> and one <c>.csproj</c> so auto-discovery resolves on the
    /// directory it returns (that directory's own level wins before any parent is consulted), plus
    /// the git metadata <paramref name="shape"/> asks for — fabricated with plain file/directory
    /// writes rather than a real <c>git worktree add</c>, since <c>HasLinkedWorktreeAmbiguity</c>
    /// reads nothing but the presence and kind of those entries and a subprocess would only make the
    /// test slower. Returns the directory to run from, which is the checkout root except for
    /// <see cref="CheckoutShape.LinkedWorktreeAboveTheSolution"/>.
    /// </summary>
    private string CreateCheckoutFixture(CheckoutShape shape)
    {
        var root = Path.Combine(Path.GetTempPath(), $"RoselineCheckout_{shape}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _checkoutFixtures.Add(root);

        var solutionDirectory = shape == CheckoutShape.LinkedWorktreeAboveTheSolution
            ? Directory.CreateDirectory(Path.Combine(root, "src")).FullName
            : root;

        File.WriteAllText(
            Path.Combine(solutionDirectory, "Checkout.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>");
        File.WriteAllText(
            Path.Combine(solutionDirectory, "Checkout.sln"),
            "Microsoft Visual Studio Solution File, Format Version 12.00\n");

        var dotGit = Path.Combine(root, ".git");
        switch (shape)
        {
            case CheckoutShape.LinkedWorktree:
            case CheckoutShape.LinkedWorktreeAboveTheSolution:
                File.WriteAllText(dotGit, "gitdir: /somewhere/.git/worktrees/fixture\n");
                break;
            case CheckoutShape.MainCheckoutWithLinkedWorktrees:
                Directory.CreateDirectory(Path.Combine(dotGit, "worktrees", "some-worktree-name"));
                File.WriteAllText(Path.Combine(dotGit, "worktrees", "some-worktree-name", "HEAD"), "ref: refs/heads/wt\n");
                break;
            case CheckoutShape.PlainCheckout:
                Directory.CreateDirectory(dotGit);
                break;
            default:
                // NotARepository — nothing to create. The temp directory has no `.git` above it
                // either, so the upward walk runs out rather than answering from an entry.
                break;
        }

        return solutionDirectory;
    }

    /// <summary>
    /// Runs <paramref name="body"/> with the process working directory at <paramref name="directory"/>,
    /// restoring the original in a <c>finally</c>. Safe only because every class in
    /// <see cref="McpProtocolCollection"/> is <c>DisableParallelization</c>'d.
    /// </summary>
    /// <param name="directory">The directory to run from.</param>
    /// <param name="body">
    /// Receives the directory as the process now reports it: on macOS <c>Path.GetTempPath()</c> is a
    /// symlink (<c>/var/…</c> → <c>/private/var/…</c>), and the server resolves the second form.
    /// </param>
    private static async Task InDirectoryAsync(string directory, Func<string, Task> body)
    {
        var original = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(directory);
        try
        {
            await body(Directory.GetCurrentDirectory());
        }
        finally
        {
            Directory.SetCurrentDirectory(original);
        }
    }

    /// <summary>Arguments for <paramref name="tool"/> with no <c>project</c> and the given preview mode.</summary>
    private static Dictionary<string, object?> WriteArguments(string tool, bool previewOnly)
    {
        var arguments = new Dictionary<string, object?> { ["previewOnly"] = previewOnly };
        switch (tool)
        {
            case "apply_fixes":
                arguments["ids"] = new[] { "RCS1213" };
                break;
            case "edit_member":
                arguments["symbol"] = "Foo.Bar";
                arguments["operation"] = "delete";
                break;
            default:
                arguments["symbol"] = "Foo";
                arguments["newName"] = "Bar";
                break;
        }

        return arguments;
    }

    /// <summary>An <see cref="ICodeEditService"/> that reports a change for both write operations.</summary>
    private static ICodeEditService FakeCodeEditReportingAChange()
    {
        var edit = A.Fake<ICodeEditService>();
        A.CallTo(() => edit.EditMemberAsync(
                A<string>._, A<string>._, A<string>._, A<string>._, A<bool>._, A<bool>._, A<int>._, A<CancellationToken>._))
            .ReturnsLazily((string _, string _, string _, string _, bool previewOnly, bool _, int _, CancellationToken _) =>
                Task.FromResult(new EditMemberResponse { PreviewOnly = previewOnly, ChangedFiles = { "src/Foo.cs" } }));
        A.CallTo(() => edit.RenameSymbolAsync(
                A<string>._, A<string>._, A<string>._, A<bool>._, A<bool>._, A<int>._, A<IProgress<ProgressNotificationValue>?>._, A<CancellationToken>._))
            .ReturnsLazily((string _, string _, string _, bool previewOnly, bool _, int _, IProgress<ProgressNotificationValue>? _, CancellationToken _) =>
                Task.FromResult(new RenameSymbolResponse { PreviewOnly = previewOnly, ChangedFiles = { "src/Foo.cs" } }));
        return edit;
    }

    /// <summary>The parsed response envelope of a tool call.</summary>
    private static JsonElement EnvelopeOf(CallToolResult result) =>
        JsonDocument.Parse((result.Content[0] as TextContentBlock)!.Text).RootElement;

    /// <summary>
    /// Asserts that a response is the #240 worktree refusal specifically — not merely *a*
    /// <c>ValidationError</c>.
    /// </summary>
    /// <remarks>
    /// The type alone proves nothing here: auto-discovery finding nothing, and auto-discovery
    /// finding several candidates, are both <c>ArgumentException</c> → <c>ValidationError</c>
    /// — so a test that checked only the type would stay green if the guard were
    /// deleted and the fixture merely stopped resolving. The message is what tells the two apart.
    /// <c>resolvedPath</c> is asserted alongside it because a target *was* resolved before the
    /// refusal, and <c>docs/API.md</c> § Which checkout answered promises the field on every failure
    /// that got that far — naming the checkout that was refused, machine-readably.
    /// </remarks>
    private static void ShouldBeTheWorktreeRefusal(JsonElement payload, string expectedTarget)
    {
        payload.GetProperty("ok").GetBoolean()
            .ShouldBeFalse("a 'project' that names no checkout cannot say which of several to write to");

        var error = payload.GetProperty("error");
        error.GetProperty("type").GetString().ShouldBe("ValidationError");
        error.GetProperty("message").GetString()
            .ShouldNotBeNull()
            .ShouldContain(
                "Refusing to write: 'project' does not name a checkout",
                Case.Sensitive,
                "a bare ValidationError is also what a failed auto-discovery produces — the message "
                + "is what proves the worktree guard is the thing that fired");
        error.GetProperty("resolvedPath").GetString().ShouldBe(expectedTarget);
    }

    private static ICodeFixService FakeCodeFixReportingAChange()
    {
        var codeFix = A.Fake<ICodeFixService>();
        A.CallTo(() => codeFix.ApplyFixesAsync(
                A<string>._, A<List<string>>._, A<bool>._, A<bool>._, A<int>._, A<IProgress<ProgressNotificationValue>?>._, A<CancellationToken>._))
            .ReturnsLazily((string _, List<string> _, bool previewOnly, bool _, int _, IProgress<ProgressNotificationValue>? _, CancellationToken _) =>
                Task.FromResult(new ApplyFixesResponse { PreviewOnly = previewOnly, ChangedFiles = { "Fixture.cs" } }));
        return codeFix;
    }

    private static Task<McpProtocolTestHost> StartHostAsync(
        ICodeFixService? codeFixService = null,
        ICodeEditService? editService = null,
        Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>>? elicitationHandler = null)
        => McpProtocolTestHost.StartAsync(
            services =>
            {
                services.AddSingleton(codeFixService ?? FakeCodeFixReportingAChange());
                services.AddSingleton(A.Fake<ISolutionAnalyzerService>());
                services.AddSingleton(A.Fake<ICodeNavigationService>());
                services.AddSingleton(editService ?? FakeCodeEditReportingAChange());
                services.AddSingleton<IDiffService, DiffService>();
                services.AddSingleton<IPatchService, PatchService>();
            },
            elicitationHandler);

    [Theory]
    [InlineData("apply_fixes")]
    [InlineData("edit_member")]
    [InlineData("rename_symbol")]
    public async Task An_Explicit_Write_Runs_Once_And_Never_Asks_The_Client(string tool)
    {
        // The client can elicit and would decline: previewOnly:false is the caller's whole consent.
        var elicited = false;
        var codeFix = FakeCodeFixReportingAChange();
        var edit = FakeCodeEditReportingAChange();
        var project = Path.Combine(CreateCheckoutFixture(CheckoutShape.PlainCheckout), "Checkout.csproj");

        await using var host = await StartHostAsync(
            codeFix,
            edit,
            (_, _) => { elicited = true; return new ValueTask<ElicitResult>(new ElicitResult { Action = "decline" }); });

        var arguments = WriteArguments(tool, previewOnly: false);
        arguments["project"] = project;
        var result = await host.Client.CallToolAsync(
            tool, arguments, cancellationToken: TestContext.Current.CancellationToken);

        elicited.ShouldBeFalse();
        EnvelopeOf(result).GetProperty("data").GetProperty("previewOnly").GetBoolean().ShouldBeFalse();
        var serviceCalls = Fake.GetCalls(codeFix).Concat(Fake.GetCalls(edit)).ToList();
        serviceCalls.ShouldHaveSingleItem().Arguments[0].ShouldBe(project);
    }

    [Theory]
    [InlineData("apply_fixes", CheckoutShape.LinkedWorktree)]
    [InlineData("edit_member", CheckoutShape.LinkedWorktree)]
    [InlineData("rename_symbol", CheckoutShape.LinkedWorktree)]
    [InlineData("edit_member", CheckoutShape.LinkedWorktreeAboveTheSolution)]
    public async Task Omitted_Project_Write_Is_Refused_When_The_Checkout_Is_A_Linked_Worktree(
        string tool, CheckoutShape shape)
    {
        // #240. One MCP server process, several sibling worktrees of one repository, and a caller
        // that omitted `project`: auto-discovery answers from the SERVER's working directory, and
        // because every checkout holds the same project at the same relative path it answers with a
        // real, plausible target — in the wrong tree. Nothing about the response says so, because
        // nothing about it is a miss: the write succeeds. `resolvedPath` discloses the checkout in
        // the response to the call that already wrote the file, which is disclosure, not a guard.
        //
        // So the omitted-`project` write is refused before anything is written. All three write
        // tools, because each one calls the shared guard independently; and one case with the `.git`
        // marker an ancestor above the solution — the ordinary repository layout, and the only one
        // that walks rather than answering from the target's own directory.
        var worktree = CreateCheckoutFixture(shape);

        await using var host = await StartHostAsync();

        await InDirectoryAsync(worktree, async resolved =>
        {
            var result = await host.Client.CallToolAsync(
                tool, WriteArguments(tool, previewOnly: false), cancellationToken: TestContext.Current.CancellationToken);

            ShouldBeTheWorktreeRefusal(EnvelopeOf(result), Path.Combine(resolved, "Checkout.sln"));
        });
    }

    [Theory]
    [InlineData(".", "Checkout.csproj")]
    [InlineData("Checkout", "Checkout.csproj")]
    [InlineData("./Checkout.csproj", "Checkout.csproj")]
    [InlineData("Checkout.sln", "Checkout.sln")]
    public async Task Non_Absolute_Project_Write_Is_Refused_When_The_Checkout_Is_A_Linked_Worktree(
        string project, string expectedFile)
    {
        // #245. #243 exempted any non-blank `project`, on the grounds that a caller who supplies one
        // has named the checkout they mean. Only a fully-qualified path actually does: every spelling
        // below is resolved by ProjectLoader.ResolveTargetPath against Directory.GetCurrentDirectory()
        // — the SERVER's working directory, the one fact the caller cannot see — so each lands in
        // exactly the tree an omitted `project` would, and `project: "."` or a bare project name is
        // the most natural thing for a model to type. One row per resolution branch: the directory
        // branch ("." → *.csproj glob), the bare-name recursive sweep, the verbatim .csproj branch,
        // and the .sln branch, which is the one that resolves to a solution rather than a project.
        var worktree = CreateCheckoutFixture(CheckoutShape.LinkedWorktree);

        await using var host = await StartHostAsync();

        await InDirectoryAsync(worktree, async resolved =>
        {
            var arguments = WriteArguments("edit_member", previewOnly: false);
            arguments["project"] = project;

            var result = await host.Client.CallToolAsync(
                "edit_member", arguments, cancellationToken: TestContext.Current.CancellationToken);

            ShouldBeTheWorktreeRefusal(EnvelopeOf(result), Path.Combine(resolved, expectedFile));
        });
    }

    [Theory]
    [InlineData("apply_fixes")]
    [InlineData("edit_member")]
    [InlineData("rename_symbol")]
    public async Task Omitted_Project_Write_Is_Refused_From_A_Main_Checkout_With_Linked_Worktrees(string tool)
    {
        // The other side of the same ambiguity, and the side the reported incident actually wrote
        // into: the server's cwd was the MAIN checkout, and the sub-agent that meant its own worktree
        // got the main one. A main checkout with `.git/worktrees/` entries is exactly as unable to
        // stand for "the checkout the caller meant" as a linked worktree is.
        var main = CreateCheckoutFixture(CheckoutShape.MainCheckoutWithLinkedWorktrees);

        await using var host = await StartHostAsync();

        await InDirectoryAsync(main, async resolved =>
        {
            var result = await host.Client.CallToolAsync(
                tool, WriteArguments(tool, previewOnly: false), cancellationToken: TestContext.Current.CancellationToken);

            ShouldBeTheWorktreeRefusal(EnvelopeOf(result), Path.Combine(resolved, "Checkout.sln"));
        });
    }

    [Theory]
    [InlineData(CheckoutShape.PlainCheckout, null)]
    [InlineData(CheckoutShape.NotARepository, null)]
    [InlineData(CheckoutShape.PlainCheckout, ".")]
    [InlineData(CheckoutShape.PlainCheckout, "Checkout")]
    [InlineData(CheckoutShape.PlainCheckout, "Checkout.sln")]
    public async Task Write_Is_Never_Refused_From_A_Plain_Non_Worktree_Checkout(
        CheckoutShape shape, string? project)
    {
        // The regression guard on the other side, for both unambiguous shapes: a `.git` DIRECTORY
        // with no `worktrees/` entries is one working tree, and no `.git` at all is not a repository
        // to have two checkouts of. Either way an omitted `project` names the tree unambiguously and
        // nothing changes. Most repositories are the first, and refusing them would turn a data-loss
        // fix into a usability regression for everyone it does not protect.
        //
        // #245 narrowed the exemption to a fully-qualified `project`, so the spellings it now refuses
        // from a worktree-bearing repository ride along here: what triggers the refusal is the
        // repository shape, never the spelling on its own.
        var plain = CreateCheckoutFixture(shape);

        await using var host = await StartHostAsync();

        await InDirectoryAsync(plain, async _ =>
        {
            var arguments = WriteArguments("edit_member", previewOnly: false);
            if (project is not null)
            {
                arguments["project"] = project;
            }

            var result = await host.Client.CallToolAsync(
                "edit_member", arguments, cancellationToken: TestContext.Current.CancellationToken);

            EnvelopeOf(result).GetProperty("ok").GetBoolean()
                .ShouldBeTrue("a single-working-tree repository is not ambiguous and must be unaffected");
        });
    }

    [Fact]
    public async Task Absolute_Project_Write_Is_Never_Refused_By_The_Worktree_Guard()
    {
        // The documented escape hatch, asserted from inside the ambiguous checkout: a caller who
        // names the checkout has already answered the only question the refusal asks, so the guard
        // has nothing left to protect them from — worktree or not. Since #245 "absolute" is the
        // exempting property rather than "explicit": an absolute path is the only spelling that
        // names a checkout at all, which is what the theory above pins from the other side.
        var worktree = CreateCheckoutFixture(CheckoutShape.LinkedWorktree);

        await using var host = await StartHostAsync();

        await InDirectoryAsync(worktree, async _ =>
        {
            var arguments = WriteArguments("edit_member", previewOnly: false);
            arguments["project"] = Path.Combine(worktree, "Checkout.csproj");

            var result = await host.Client.CallToolAsync(
                "edit_member", arguments, cancellationToken: TestContext.Current.CancellationToken);

            EnvelopeOf(result).GetProperty("ok").GetBoolean()
                .ShouldBeTrue("an absolute 'project' is how a caller names a checkout — it must never be refused");
        });
    }

    [Fact]
    public async Task Preview_Call_From_A_Worktree_Checkout_Is_Not_Refused()
    {
        // A preview writes nothing, so there is no wrong checkout to write into and nothing for the
        // guard to prevent.
        var worktree = CreateCheckoutFixture(CheckoutShape.LinkedWorktree);

        await using var host = await StartHostAsync();

        await InDirectoryAsync(worktree, async _ =>
        {
            var result = await host.Client.CallToolAsync(
                "edit_member",
                WriteArguments("edit_member", previewOnly: true),
                cancellationToken: TestContext.Current.CancellationToken);

            var payload = EnvelopeOf(result);
            payload.GetProperty("ok").GetBoolean().ShouldBeTrue("a preview writes nothing and must stay unrefused");
            payload.GetProperty("data").GetProperty("previewOnly").GetBoolean().ShouldBeTrue();
        });
    }
}
