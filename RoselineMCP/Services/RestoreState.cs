using Microsoft.CodeAnalysis;

namespace RoselineMCP.Services;

/// <summary>
/// Detects projects whose NuGet restore never ran — the state of a fresh git worktree (#294). Such a
/// project loads without its package references (and, multi-targeted, without its framework ones), so
/// every type from them is unresolved.
/// </summary>
public static class RestoreState
{
    /// <summary>Missing type, namespace, assembly or name: what an unrestored project's errors look like.</summary>
    public static readonly HashSet<string> MissingReferenceIds = ["CS0246", "CS0234", "CS0012", "CS0103"];

    /// <summary>
    /// Whether an MSBuild-loaded project was never restored: no <c>project.assets.json</c> one or two
    /// levels above its intermediate assembly (<c>obj/&lt;config&gt;/&lt;tfm&gt;/</c>, or the artifacts
    /// layout's <c>obj/&lt;project&gt;/&lt;pivot&gt;/</c>). In-memory projects have no intermediate
    /// path and are never reported. A project with no packages compiles without a restore, so callers
    /// also check for <see cref="MissingReferenceIds"/> errors before acting on this.
    /// </summary>
    // ponytail: a custom BaseIntermediateOutputPath elsewhere, or a packages.config project, reads as unrestored; read MSBuild's ProjectAssetsFile if that bites.
    public static bool IsUnrestored(Project project)
    {
        var directory = Path.GetDirectoryName(project.CompilationOutputInfo.AssemblyPath);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        for (var level = 0; level < 2 && (directory = Path.GetDirectoryName(directory)) is not null; level++)
        {
            if (File.Exists(Path.Combine(directory, "project.assets.json")))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The note the read tools attach when a project of <paramref name="solution"/> is unrestored and
    /// its declarations already miss a type, or <see langword="null"/>. Without it the answers degrade
    /// silently: an unresolved <c>CancellationToken</c> prints its <c>= default</c> as <c>= null</c>, and
    /// references into package types are missing. Declaration diagnostics only (signatures, usings), so
    /// the check stays cheap; restored projects cost two file probes.
    /// </summary>
    public static async Task<List<string>?> DescribeAsync(Solution solution, CancellationToken cancellationToken)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            if (!project.SupportsCompilation || !IsUnrestored(project))
            {
                continue;
            }

            var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is not null && compilation.GetDeclarationDiagnostics(cancellationToken)
                    .Any(d => d.Severity == DiagnosticSeverity.Error && MissingReferenceIds.Contains(d.Id)))
            {
                names.Add(project.Name);
            }
        }

        return names.Count == 0
            ? null
            :
            [
                "Not restored: " + string.Join(", ", names)
                + " has no project.assets.json and its declarations miss types (run `dotnet restore`)."
                + " Types from its packages are unresolved, so signatures can be wrong (`= null` for `= default`)"
                + " and references into those types are missing."
            ];
    }
}
