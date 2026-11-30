using FakeItEasy;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using RoselineMCP.Services;
using Shouldly;

namespace RoselineMCP.Tests.Services;

/// <summary>
/// #294: a project whose packages were never restored (a fresh git worktree) loads without its
/// package references, so every use of a package type is an error. That noise must not surface as
/// <c>compiles: false</c> or bogus deltas — the verdict says the project could not be verified.
/// </summary>
public sealed class UnrestoredProjectVerificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "roseline-unrestored", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Unrestored_Project_Is_Left_Out_Of_The_Verdict_And_Named()
    {
        Directory.CreateDirectory(_root);
        var csproj = Path.Combine(_root, "App.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "A.cs"), "public class A { public string M() => Newtonsoft.Json.JsonConvert.SerializeObject(1); }");

        var loader = new ProjectLoader(A.Fake<ILogger<ProjectLoader>>(), new MSBuildService(A.Fake<ILogger<MSBuildService>>()));
        using var loaded = await loader.LoadAsync(csproj, TestContext.Current.CancellationToken);
        var baseline = loaded.Solution;
        var document = loaded.Project.Documents.Single(d => d.Name == "A.cs");
        var candidate = baseline.WithDocumentText(document.Id,
            SourceText.From("public class A { public string M() => Newtonsoft.Json.JsonConvert.SerializeObject(2); }"));

        var verdict = await TestVerification.New().VerifyAsync(
            baseline, candidate, loaded.BaseDirectory, cancellationToken: TestContext.Current.CancellationToken);

        verdict.Compiles.ShouldBeNull();
        verdict.Introduced.ShouldBeNull();
        verdict.Resolved.ShouldBeNull();
        verdict.Preexisting.ShouldBe(0);
        verdict.ScopeComplete.ShouldBeFalse();
        verdict.Notes.ShouldNotBeNull();
        verdict.Notes.ShouldContain(note => note.Contains("App") && note.Contains("dotnet restore"));
    }

    [Fact]
    public async Task Navigation_On_An_Unrestored_Project_Says_So()
    {
        // A package type in a signature: unresolved until restore, so the outline cannot be trusted.
        Directory.CreateDirectory(_root);
        var csproj = Path.Combine(_root, "App.csproj");
        File.WriteAllText(csproj, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup>
              <ItemGroup><PackageReference Include="Newtonsoft.Json" Version="13.0.3" /></ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_root, "A.cs"), "using Newtonsoft.Json; public class A { public JsonSerializerSettings S() => new(); }");

        var loader = new ProjectLoader(A.Fake<ILogger<ProjectLoader>>(), new MSBuildService(A.Fake<ILogger<MSBuildService>>()));
        var navigation = new CodeNavigationService(A.Fake<ILogger<CodeNavigationService>>(), loader);

        var response = await navigation.SearchSymbolsAsync(csproj, null, "A.cs", [], 10, TestContext.Current.CancellationToken);

        response.Notes.ShouldNotBeNull();
        response.Notes.ShouldContain(note => note.Contains("App") && note.Contains("dotnet restore"));

        // Its usual symptom, "Symbol not found", carries the same note for error.hint.
        var failure = await Should.ThrowAsync<Exception>(() =>
            navigation.GetSymbolInfoAsync(csproj, "Missing", false, TestContext.Current.CancellationToken));
        failure.Data.Values.OfType<string>().ShouldContain(value => value.Contains("dotnet restore"));
    }
}
