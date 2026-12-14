using System.Collections.Frozen;
using System.Runtime.CompilerServices;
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
    /// The note a read tool attaches when a project of <paramref name="solution"/> is unrestored and
    /// its declarations already miss a type; otherwise <see langword="null"/>. Without it the answer
    /// degrades silently: an unresolved <c>CancellationToken</c> prints its <c>= default</c> as
    /// <c>= null</c>, and references into package types are missing. The whole solution, because the
    /// navigation tools answer from all of it. Restored projects cost two file probes; an unrestored
    /// one is bound to declaration level once per compilation (cached). Never throws, except on
    /// cancellation: a note must not fail a call that already has its answer.
    /// </summary>
    // ponytail: declaration diagnostics only, so a project that uses package types solely inside method bodies gets no note; widen to GetDiagnostics if that bites.
    internal static async Task<List<string>?> DescribeAsync(Solution solution, CancellationToken cancellationToken)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var noCoreLibrary = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var project in solution.Projects)
            {
                if (!project.SupportsCompilation)
                {
                    continue;
                }

                // ponytail: only compilations this call already built are checked for the BCL, so a project the answer never touched goes unnamed; asking every project would compile the whole solution on each read.
                if (project.TryGetCompilation(out var built) && MissesCoreLibrary(built))
                {
                    noCoreLibrary.Add(project.Name);
                    continue;
                }

                if (!IsUnrestored(project))
                {
                    continue;
                }

                var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                if (compilation is null)
                {
                    continue;
                }

                // A missing BCL is not fixed by a restore: name it as what it is, never as both.
                if (MissesCoreLibrary(compilation))
                {
                    noCoreLibrary.Add(project.Name);
                }
                else if (DeclarationsMissTypes(compilation, cancellationToken))
                {
                    names.Add(project.Name);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        var notes = new List<string>();
        if (noCoreLibrary.Count > 0)
        {
            notes.Add(CoreLibraryNote(noCoreLibrary));
        }

        if (names.Count > 0)
        {
            notes.Add(
                "Not restored (no project.assets.json, and declarations already miss types): "
                + string.Join(", ", names)
                + ". Run `dotnet restore`. Until then package types are unresolved, so signatures in those"
                + " projects can be wrong (`= null` for `= default`) and references into those types are missing.");
        }

        return notes.Count == 0 ? null : notes;
    }

    /// <summary>
    /// Whether <paramref name="compilation"/> cannot resolve <c>System.Object</c> — no base class
    /// library at all (#325). The usual case is a non-SDK-style .NET Framework project on a machine
    /// without its reference assemblies: every overload, callee and signature is then unreliable.
    /// Roslyn caches special types per compilation, so this costs one lookup.
    /// </summary>
    internal static bool MissesCoreLibrary(Compilation compilation) =>
        compilation.GetSpecialType(SpecialType.System_Object).TypeKind == TypeKind.Error;

    /// <summary>The note naming projects whose base class library does not resolve, with the remedy that works.</summary>
    internal static string CoreLibraryNote(IEnumerable<string> projectNames) =>
        "Base class library not resolved: "
        + string.Join(", ", projectNames)
        + ". These projects compile against no framework, so overloads, callees and signatures are unreliable."
        + " For a non-SDK-style .NET Framework project, convert it to SDK-style keeping its target framework"
        + " (e.g. net45) and add a PackageReference to Microsoft.NETFramework.ReferenceAssemblies.";

    private static readonly ConditionalWeakTable<Compilation, StrongBox<bool>> MissesTypes = new();

    private static bool DeclarationsMissTypes(Compilation compilation, CancellationToken cancellationToken) =>
        MissesTypes.GetValue(compilation, c => new StrongBox<bool>(c.GetDeclarationDiagnostics(cancellationToken)
            .Any(d => d.Severity == DiagnosticSeverity.Error && MissingReferenceIds.Contains(d.Id)))).Value;

    /// <summary>
    /// Records the restore note on a failing read, where it matters most: an unrestored project's
    /// usual symptom is <c>Symbol not found</c>. Best-effort — it never masks the original failure.
    /// </summary>
    internal static async Task StampAsync(Exception ex, Solution solution, CancellationToken cancellationToken)
    {
        if (ex is OperationCanceledException || ex.Data is not { IsReadOnly: false } data || data.Contains(HintKey))
        {
            return;
        }

        try
        {
            if (await DescribeAsync(solution, cancellationToken).ConfigureAwait(false) is { } notes)
            {
                data[HintKey] = string.Join(" ", notes);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled while building the hint: the caller is already rethrowing the failure that matters.
        }
    }
}
