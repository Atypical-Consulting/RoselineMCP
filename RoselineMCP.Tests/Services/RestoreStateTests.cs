using FakeItEasy;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using RoselineMCP.Services;
using Shouldly;

namespace RoselineMCP.Tests.Services;

/// <summary>
/// #325: a project whose base class library never resolves (a non-SDK .NET Framework project on a
/// machine without its reference assemblies) degrades every semantic answer. It must be named, with
/// the remedy, rather than answered as if nothing were wrong.
/// </summary>
public sealed class RestoreStateTests
{
    /// <summary>A two-project solution: <c>Modern</c> resolves its framework, <c>Legacy</c> has no references at all.</summary>
    private static (AdhocWorkspace Workspace, Project Anchor) SolutionWithALegacyProject()
    {
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
        [
            ("Modern", [("Ok.cs", "public class Ok { public string M() => \"\"; }")]),
            ("Legacy", [("Old.cs", "public class Old { public string M() => \"\"; }")]),
        ]);
        var legacy = anchor.Solution.Projects.Single(p => p.Name == "Legacy");
        var solution = anchor.Solution.WithProjectMetadataReferences(legacy.Id, []);
        return (workspace, solution.GetProject(anchor.Id)!);
    }

    [Fact]
    public async Task Navigation_Names_A_Project_Whose_Base_Class_Library_Does_Not_Resolve()
    {
        var (workspace, anchor) = SolutionWithALegacyProject();
        using var _ = workspace;
        var navigation = new CodeNavigationService(
            A.Fake<ILogger<CodeNavigationService>>(), AdhocProjectBuilder.FakeLoaderFor(workspace, anchor));

        var response = await navigation.SearchSymbolsAsync("Modern", "O*", null, [], 50, TestContext.Current.CancellationToken);

        response.Notes.ShouldNotBeNull();
        var note = response.Notes.ShouldHaveSingleItem();
        note.ShouldStartWith("Base class library not resolved: Legacy.");
        note.ShouldNotContain("Modern");
        note.ShouldContain("Microsoft.NETFramework.ReferenceAssemblies");
    }

    [Fact]
    public async Task Navigation_Adds_No_Note_When_Every_Project_Resolves_Its_Base_Class_Library()
    {
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
            [("Modern", [("Ok.cs", "public class Ok { public string M() => \"\"; }")])]);
        using var _ = workspace;
        var navigation = new CodeNavigationService(
            A.Fake<ILogger<CodeNavigationService>>(), AdhocProjectBuilder.FakeLoaderFor(workspace, anchor));

        var response = await navigation.SearchSymbolsAsync("Modern", "O*", null, [], 50, TestContext.Current.CancellationToken);

        response.Notes.ShouldBeNull();
    }

    [Fact]
    public async Task Verification_Names_A_Project_Whose_Base_Class_Library_Does_Not_Resolve()
    {
        var (workspace, anchor) = SolutionWithALegacyProject();
        using var _ = workspace;

        var verdict = await TestVerification.New().VerifyAsync(
            null, anchor.Solution, null, cancellationToken: TestContext.Current.CancellationToken);

        verdict.Notes.ShouldNotBeNull();
        verdict.Notes.ShouldContain(note => note.StartsWith("Base class library not resolved: Legacy."));
        verdict.Scope.ShouldBe(["Legacy", "Modern"]);
    }

    /// <summary>
    /// The real #325 shape: Legacy has an intermediate path and no project.assets.json, so it also
    /// reads as unrestored, and its <c>using System;</c> raises CS0246 — the restore check's trigger.
    /// </summary>
    private static (AdhocWorkspace Workspace, Project Anchor) SolutionWithAnUnrestoredLegacyProject()
    {
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
        [
            ("Modern", [("Ok.cs", "public class Ok { public string M() => \"\"; }")]),
            ("Legacy", [("Old.cs", "using System; public class Old { public string M() => \"\"; }")]),
        ]);
        var legacy = anchor.Solution.Projects.Single(p => p.Name == "Legacy");
        var output = Path.Combine(Path.GetTempPath(), "roseline-325", Guid.NewGuid().ToString("n"), "obj", "Debug", "net45", "Legacy.dll");
        var solution = anchor.Solution
            .WithProjectMetadataReferences(legacy.Id, [])
            .WithProjectCompilationOutputInfo(legacy.Id, new CompilationOutputInfo().WithAssemblyPath(output));
        return (workspace, solution.GetProject(anchor.Id)!);
    }

    [Fact]
    public async Task Verification_Names_An_Unrestored_Legacy_Project_By_Its_Missing_Library_Not_As_Unrestored()
    {
        var (workspace, anchor) = SolutionWithAnUnrestoredLegacyProject();
        using var _ = workspace;

        var verdict = await TestVerification.New().VerifyAsync(
            null, anchor.Solution, null, cancellationToken: TestContext.Current.CancellationToken);

        verdict.Notes.ShouldNotBeNull();
        verdict.Notes.ShouldContain(note => note.StartsWith("Base class library not resolved: Legacy."));
        verdict.Notes.ShouldNotContain(note => note.Contains("dotnet restore"));
        verdict.Scope.ShouldBe(["Legacy", "Modern"]);
    }

    [Fact]
    public async Task Navigation_Names_An_Unrestored_Legacy_Project_By_Its_Missing_Library_Not_As_Unrestored()
    {
        var (workspace, anchor) = SolutionWithAnUnrestoredLegacyProject();
        using var _ = workspace;
        var navigation = new CodeNavigationService(
            A.Fake<ILogger<CodeNavigationService>>(), AdhocProjectBuilder.FakeLoaderFor(workspace, anchor));

        // A file outline of Modern never builds Legacy: only the unrestored path can reach it.
        var response = await navigation.SearchSymbolsAsync("Modern", null, "Ok.cs", [], 50, TestContext.Current.CancellationToken);

        var note = response.Notes.ShouldHaveSingleItem();
        note.ShouldStartWith("Base class library not resolved: Legacy.");
        note.ShouldNotContain("dotnet restore");
    }

    [Fact]
    public async Task A_Failed_Read_Carries_The_Missing_Library_Note_As_Its_Hint()
    {
        var (workspace, anchor) = SolutionWithALegacyProject();
        using var _ = workspace;
        var navigation = new CodeNavigationService(
            A.Fake<ILogger<CodeNavigationService>>(), AdhocProjectBuilder.FakeLoaderFor(workspace, anchor));

        var failure = await Should.ThrowAsync<Exception>(() =>
            navigation.GetSymbolInfoAsync("Modern", "Missing", false, TestContext.Current.CancellationToken));

        failure.Data.Values.OfType<string>().ShouldContain(value => value.StartsWith("Base class library not resolved: Legacy."));
    }
}
