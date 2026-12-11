using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoselineMCP.Interfaces;

namespace RoselineMCP.Services;

/// <summary>
/// Service for managing MSBuild registration and workspace creation.
/// </summary>
public class MSBuildService : IMSBuildService
{
    private readonly ILogger<MSBuildService> _logger;
    private static bool _msBuildRegistered;
    private static readonly Lock _msBuildLock = new();
    private volatile bool _workloadResolverDisabled;

    // Replaced (never mutated) on each registration attempt, so CreateWorkspace reads a complete list.
    private volatile IReadOnlyList<string> _registrationFailures = [];

    /// <summary>
    /// The global property that switches the SDK's workload imports off — the same switch as the
    /// <c>MSBuildEnableWorkloadResolver=false</c> environment variable <c>dotnet build</c> users
    /// set to get past MSB4242.
    /// </summary>
    internal const string WorkloadResolverProperty = "MSBuildEnableWorkloadResolver";

    /// <summary>
    /// Initializes a new instance of the MSBuildService.
    /// </summary>
    /// <param name="logger">Logger for diagnostic output.</param>
    public MSBuildService(ILogger<MSBuildService> logger)
    {
        _logger = logger;
        EnsureMSBuildRegistered();
    }

    /// <inheritdoc/>
    public void EnsureMSBuildRegistered()
    {
        lock (_msBuildLock)
        {
            if (_msBuildRegistered)
            {
                return;
            }

            // Someone else in the process may already have registered MSBuild (RegisterInstance
            // throws in that case) — treat that as success rather than a failure to limp past.
            if (MSBuildLocator.IsRegistered)
            {
                _msBuildRegistered = true;
                return;
            }

            var failures = new List<string>();
            try
            {
                // Query from the app directory, never the process cwd: the Locator resolves SDKs
                // against its working directory and throws when a global.json there pins an SDK
                // that isn't installed — which would disable every tool for the session (#316).
                var instances = QuerySdkInstances(SdkQueryDirectories, failures);
                foreach (var failure in failures)
                {
                    _logger.LogWarning("Could not query .NET SDKs from {Failure}", failure);
                }

                // Register the newest SDK, not whatever the locator happens to enumerate first —
                // older SDKs may not be able to load projects targeting newer frameworks.
                var instance = SelectPreferredInstance(instances, i => i.Version);
                if (instance is not null)
                {
                    MSBuildLocator.RegisterInstance(instance);
                    _msBuildRegistered = true;
                    _logger.LogInformation(
                        "MSBuild registered: {Name} {Version} ({Path})",
                        instance.Name,
                        instance.Version,
                        instance.MSBuildPath);
                }
                else
                {
                    _logger.LogWarning("No MSBuild instances found");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to register MSBuild");
            }
            finally
            {
                _registrationFailures = failures;
            }
        }
    }

    /// <summary>
    /// Picks the instance with the highest version. Generic so the selection policy is unit
    /// testable — <see cref="VisualStudioInstance"/> has an internal constructor and cannot be
    /// faked in tests.
    /// </summary>
    internal static T? SelectPreferredInstance<T>(IReadOnlyList<T> instances, Func<T, Version> getVersion)
        where T : class
        => instances.OrderByDescending(getVersion).FirstOrDefault();

    /// <summary>
    /// Returns the result of <paramref name="query"/> for the first directory it does not throw
    /// for. The Locator resolves SDKs against a working directory and throws
    /// <see cref="InvalidOperationException"/> when a <c>global.json</c> there cannot be satisfied;
    /// each such failure is appended to <paramref name="failures"/> as <c>"&lt;dir&gt;: &lt;first
    /// line of the message&gt;"</c>. Returns an empty list when every directory throws. Generic for
    /// the same reason as <see cref="SelectPreferredInstance{T}"/>.
    /// </summary>
    internal static IReadOnlyList<T> QueryFirstResolvable<T>(
        IReadOnlyList<string> directories,
        Func<string, IReadOnlyList<T>> query,
        List<string> failures)
    {
        foreach (var dir in directories)
        {
            try
            {
                return query(dir);
            }
            catch (InvalidOperationException ex)
            {
                failures.Add($"{dir}: {ex.Message.Split('\n')[0].Trim()}");
            }
        }

        return [];
    }

    /// <summary>
    /// The directories SDK instances are queried from, in order: the app directory, then the temp
    /// directory — never the process cwd, whose <c>global.json</c> belongs to whoever launched us.
    /// </summary>
    internal static IReadOnlyList<string> SdkQueryDirectories => [AppContext.BaseDirectory, Path.GetTempPath()];

    /// <summary>
    /// Queries .NET SDK instances from the first of <paramref name="directories"/> whose
    /// <c>global.json</c> resolves, recording each failure in <paramref name="failures"/>.
    /// </summary>
    internal static IReadOnlyList<VisualStudioInstance> QuerySdkInstances(
        IReadOnlyList<string> directories,
        List<string> failures)
        => QueryFirstResolvable(
            directories,
            dir => MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
            {
                DiscoveryTypes = DiscoveryType.DotNetSdk,
                WorkingDirectory = dir,
            }).ToArray(),
            failures);

    /// <summary>
    /// Builds the <see cref="CreateWorkspace"/> error. When a directory's SDK resolution failed, the
    /// SDK was found and <c>global.json</c> resolution is what broke, so each directory tried is
    /// named with hostfxr's message instead of advising an install.
    /// </summary>
    internal static string RegistrationFailureMessage(IReadOnlyList<string> failures)
    {
        const string Header = "No .NET SDK could be registered for MSBuild.";
        if (failures.Count == 0)
        {
            return $"{Header} No SDK instances were found — install the .NET SDK or check that 'dotnet' is on PATH. See earlier log entries for the underlying registration error.";
        }

        return string.Join(' ', [Header, .. failures.Select(f => $"Tried {f.TrimEnd('.')}.")]);
    }

    /// <inheritdoc/>
    public bool WorkloadResolverDisabled => _workloadResolverDisabled;

    /// <summary>
    /// Whether a <c>WorkspaceFailed</c> message is the SDK's workload resolver failing — what a
    /// workload set with missing or corrupt manifests does to <b>every</b> SDK-style project
    /// (MSB4242: "Workload set version … has missing manifests … Run dotnet workload repair").
    /// </summary>
    internal static bool IsWorkloadResolverFailure(string message)
        => message.Contains("MSBuildWorkloadSdkResolver", StringComparison.Ordinal);

    /// <inheritdoc/>
    public MSBuildWorkspace CreateWorkspace()
    {
        EnsureMSBuildRegistered();

        // Without a registered MSBuild instance, MSBuildWorkspace.Create() succeeds but every
        // subsequent load fails with a confusing assembly-resolution error. Fail fast with an
        // actionable message instead.
        if (!_msBuildRegistered)
        {
            throw new InvalidOperationException(RegistrationFailureMessage(_registrationFailures));
        }

        // A broken workload install fails the workload SDK resolver for every project, which
        // MSBuildWorkspace reports through WorkspaceFailed and then answers with projects that have
        // no documents — every symbol lookup comes back empty or not-found. Once seen, every later
        // workspace loads with the workload imports off; callers reload (see ProjectLoader).
        var workspace = _workloadResolverDisabled
            ? MSBuildWorkspace.Create(new Dictionary<string, string> { [WorkloadResolverProperty] = "false" })
            : MSBuildWorkspace.Create();

        workspace.WorkspaceFailed += (sender, e) =>
        {
            _logger.LogWarning("Workspace failed: {Message}", e.Diagnostic.Message);
            if (!_workloadResolverDisabled && IsWorkloadResolverFailure(e.Diagnostic.Message))
            {
                _workloadResolverDisabled = true;
                _logger.LogWarning(
                    "The .NET SDK workload resolver failed; loading with {Property}=false from now on. Run 'dotnet workload repair' to fix the SDK install.",
                    WorkloadResolverProperty);
            }
        };

        return workspace;
    }
}
