using System.Collections.Frozen;
using Microsoft.CodeAnalysis;

namespace RoselineMCP.Services;

/// <summary>
/// Detects projects whose NuGet restore never ran — the state of a fresh git worktree (#294). Such a
/// project loads without its package references (and, multi-targeted, without its framework ones), so
/// every type from them is unresolved.
/// </summary>
internal static class RestoreState
{
    /// <summary>Missing type, namespace, assembly or name: what an unrestored project's errors look like.</summary>
    internal static readonly FrozenSet<string> MissingReferenceIds =
        new[] { "CS0246", "CS0234", "CS0012", "CS0103" }.ToFrozenSet();

    /// <summary>
    /// The <see cref="Exception.Data"/> key a failed read carries its restore note under; the failure
    /// envelope surfaces it as <c>error.hint</c>.
    /// </summary>
    internal const string HintKey = "roseline.restoreHint";

    /// <summary>
    /// Whether an MSBuild-loaded project was never restored: no <c>project.assets.json</c> one or two
    /// levels above its intermediate assembly (<c>obj/&lt;config&gt;/&lt;tfm&gt;/</c>, or the artifacts
    /// layout's <c>obj/&lt;project&gt;/&lt;pivot&gt;/</c>). In-memory projects have no intermediate
    /// path and are never reported. A project with no packages compiles without a restore, so callers
    /// also check for <see cref="MissingReferenceIds"/> errors before acting on this.
    /// </summary>
    // ponytail: a custom BaseIntermediateOutputPath elsewhere, or a packages.config project, reads as unrestored; read MSBuild's ProjectAssetsFile if that bites.
    internal static bool IsUnrestored(Project project)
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
    /// The note a read tool attaches when <paramref name="anchor"/>, or a project it depends on, is
    /// unrestored and its declarations already miss a type; otherwise <see langword="null"/>. Without it
    /// the answer degrades silently: an unresolved <c>CancellationToken</c> prints its <c>= default</c>
    /// as <c>= null</c>, and references into package types are missing. Restored projects cost two file
    /// probes; only an unrestored one is compiled, and only to declaration level.
    /// </summary>
    // ponytail: declaration diagnostics only, so a project that uses package types solely inside method bodies gets no note; widen to GetDiagnostics if that bites.
    internal static async Task<List<string>?> DescribeAsync(Project anchor, CancellationToken cancellationToken)
    {
        var solution = anchor.Solution;
        var ids = solution.GetProjectDependencyGraph()
            .GetProjectsThatThisProjectTransitivelyDependsOn(anchor.Id)
            .Prepend(anchor.Id);

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var project in ids.Select(solution.GetProject).OfType<Project>())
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
                "Not restored (no project.assets.json, and declarations already miss types): "
                + string.Join(", ", names)
                + ". Run `dotnet restore`. Until then package types are unresolved, so signatures can be"
                + " wrong (`= null` for `= default`) and references into those types are missing."
            ];
    }

    /// <summary>
    /// Records the restore note on a failing read, where it matters most: an unrestored project's
    /// usual symptom is <c>Symbol not found</c>. Best-effort — it never masks the original failure.
    /// </summary>
    internal static async Task StampAsync(Exception ex, Project anchor, CancellationToken cancellationToken)
    {
        if (ex is OperationCanceledException || ex.Data is not { IsReadOnly: false } data || data.Contains(HintKey))
        {
            return;
        }

        try
        {
            if (await DescribeAsync(anchor, cancellationToken).ConfigureAwait(false) is [var note])
            {
                data[HintKey] = note;
            }
        }
        catch (Exception hintFailure) when (hintFailure is not OutOfMemoryException)
        {
            // The hint is optional; the caller is already rethrowing the failure that matters.
        }
    }
}
