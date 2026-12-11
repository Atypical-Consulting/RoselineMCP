using System.Reflection;
using FakeItEasy;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.Extensions.Logging;
using RoselineMCP.Services;
using Shouldly;

namespace RoselineMCP.Tests.Services;

public class MSBuildServiceTests
{
    private readonly MSBuildService _service;
    private readonly ILogger<MSBuildService> _logger;

    public MSBuildServiceTests()
    {
        _logger = A.Fake<ILogger<MSBuildService>>();
        _service = new MSBuildService(_logger);
    }

    public class EnsureMSBuildRegisteredTests : MSBuildServiceTests
    {
        [Fact]
        public void Should_Not_Throw_When_Registering()
        {
            // Act & Assert
            Should.NotThrow(() =>
            {
                _service.EnsureMSBuildRegistered();
            });
        }

        [Fact]
        public void Should_Handle_Multiple_Calls()
        {
            // Act & Assert
            Should.NotThrow(() =>
            {
                _service.EnsureMSBuildRegistered();
                _service.EnsureMSBuildRegistered(); // Second call should not throw
            });
        }
    }

    public class CreateWorkspaceTests : MSBuildServiceTests
    {
        [Fact]
        public void Should_Create_Workspace()
        {
            // Arrange
            _service.EnsureMSBuildRegistered();

            // Act
            var workspace = _service.CreateWorkspace();

            // Assert
            workspace.ShouldNotBeNull();
            workspace.ShouldBeOfType<MSBuildWorkspace>();
        }

        [Fact]
        public void Should_Create_Multiple_Workspaces()
        {
            // Arrange
            _service.EnsureMSBuildRegistered();

            // Act
            var workspace1 = _service.CreateWorkspace();
            var workspace2 = _service.CreateWorkspace();

            // Assert
            workspace1.ShouldNotBeNull();
            workspace2.ShouldNotBeNull();
            workspace1.ShouldNotBe(workspace2);
        }
    }


    /// <summary>
    /// Tests the instance-selection policy via reflection (the repo's established pattern for
    /// internal helpers): <c>VisualStudioInstance</c> has an internal constructor, so the policy
    /// is a generic internal helper exercised here with a stand-in type.
    /// </summary>
    public class SelectPreferredInstanceTests
    {
        private sealed record FakeInstance(string Name, Version Version);

        private static FakeInstance? Select(params FakeInstance[] instances)
        {
            var method = typeof(MSBuildService)
                .GetMethod("SelectPreferredInstance", BindingFlags.NonPublic | BindingFlags.Static)
                .ShouldNotBeNull()
                .MakeGenericMethod(typeof(FakeInstance));

            return (FakeInstance?)method.Invoke(null, [instances, (Func<FakeInstance, Version>)(i => i.Version)]);
        }

        [Fact]
        public void Should_Pick_Highest_Version_Not_First()
        {
            // Arrange — the newest SDK is deliberately not first in enumeration order
            var older = new FakeInstance(".NET SDK 8", new Version(8, 0, 100));
            var newest = new FakeInstance(".NET SDK 10", new Version(10, 0, 100));
            var middle = new FakeInstance(".NET SDK 9", new Version(9, 0, 200));

            // Act
            var selected = Select(older, newest, middle);

            // Assert
            selected.ShouldBe(newest);
        }

        [Fact]
        public void Should_Return_Null_When_No_Instances()
        {
            // Act & Assert
            Select().ShouldBeNull();
        }
    }

    /// <summary>
    /// The Locator resolves SDKs against a working directory, and an unsatisfiable <c>global.json</c>
    /// there makes it throw (#316). <c>QueryFirstResolvable</c> tries each candidate directory in
    /// turn and keeps every hostfxr failure for the error message.
    /// </summary>
    public class QueryFirstResolvableTests
    {
        private static IReadOnlyList<T> Query<T>(
            IReadOnlyList<string> directories, Func<string, IReadOnlyList<T>> query, List<string> failures)
        {
            var method = typeof(MSBuildService)
                .GetMethod("QueryFirstResolvable", BindingFlags.NonPublic | BindingFlags.Static)
                .ShouldNotBeNull()
                .MakeGenericMethod(typeof(T));

            try
            {
                return (IReadOnlyList<T>)method.Invoke(null, [directories, query, failures])!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }

        [Fact]
        public void Should_Skip_A_Throwing_Directory_And_Record_Its_First_Line()
        {
            var failures = new List<string>();

            var result = Query(
                ["/bad", "/good"],
                dir => dir == "/bad"
                    ? throw new InvalidOperationException("A compatible .NET SDK was not found.\nmore")
                    : (IReadOnlyList<string>)["11.0.101"],
                failures);

            result.ShouldBe(["11.0.101"]);
            failures.ShouldBe(["/bad: A compatible .NET SDK was not found."]);
        }

        [Fact]
        public void Should_Return_Empty_And_Record_Every_Directory_When_All_Throw()
        {
            var failures = new List<string>();

            var result = Query<string>(
                ["/a", "/b"],
                dir => throw new InvalidOperationException($"nope {dir}"),
                failures);

            result.ShouldBeEmpty();
            failures.ShouldBe(["/a: nope /a", "/b: nope /b"]);
        }

        [Fact]
        public void Should_Not_Query_Later_Directories_Once_One_Succeeds()
        {
            var failures = new List<string>();
            var queried = new List<string>();

            var result = Query(
                ["/first", "/second"],
                dir =>
                {
                    queried.Add(dir);
                    return (IReadOnlyList<string>)["10.0.100"];
                },
                failures);

            result.ShouldBe(["10.0.100"]);
            queried.ShouldBe(["/first"]);
            failures.ShouldBeEmpty();
        }

        [Fact]
        public void Should_Query_From_The_App_Directory_Then_Temp_Never_The_Cwd()
        {
            var directories = (IReadOnlyList<string>)typeof(MSBuildService)
                .GetProperty("SdkQueryDirectories", BindingFlags.NonPublic | BindingFlags.Static)
                .ShouldNotBeNull()
                .GetValue(null)!;

            directories.ShouldBe([AppContext.BaseDirectory, Path.GetTempPath()]);
        }

        [Fact]
        public void Should_Find_An_Sdk_Past_A_Directory_Whose_GlobalJson_Pins_An_Uninstalled_Sdk()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"RoselineGlobalJson_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                File.WriteAllText(
                    Path.Combine(tempDir, "global.json"),
                    """{"sdk":{"version":"0.0.1","rollForward":"disable"}}""");

                static IReadOnlyList<VisualStudioInstance> RealQuery(string dir) =>
                    MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
                    {
                        DiscoveryTypes = DiscoveryType.DotNetSdk,
                        WorkingDirectory = dir,
                    }).ToArray();

                // The mechanism behind #316: the Locator throws for this directory.
                Should.Throw<InvalidOperationException>(() => RealQuery(tempDir));

                // The production query (QuerySdkInstances), so dropping WorkingDirectory fails here.
                var failures = new List<string>();
                var result = (IReadOnlyList<VisualStudioInstance>)typeof(MSBuildService)
                    .GetMethod("QuerySdkInstances", BindingFlags.NonPublic | BindingFlags.Static)
                    .ShouldNotBeNull()
                    .Invoke(null, [(IReadOnlyList<string>)[tempDir, Path.GetTempPath()], failures])!;

                result.ShouldNotBeEmpty();
                failures.Count.ShouldBe(1);
                failures[0].ShouldStartWith(tempDir);
            }
            finally
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    public class RegistrationFailureMessageTests
    {
        private static string Message(params string[] failures)
            => (string)typeof(MSBuildService)
                .GetMethod("RegistrationFailureMessage", BindingFlags.NonPublic | BindingFlags.Static)
                .ShouldNotBeNull()
                .Invoke(null, [(IReadOnlyList<string>)failures])!;

        [Fact]
        public void Should_Name_Each_Directory_Tried_And_Drop_The_Install_Advice()
        {
            var message = Message(
                "/a: A compatible .NET SDK was not found.",
                "/tmp/: A compatible .NET SDK was not found.");

            message.ShouldStartWith("No .NET SDK could be registered for MSBuild.");
            message.ShouldContain("Tried /a: A compatible .NET SDK was not found.");
            message.ShouldContain("Tried /tmp/:");
            message.ShouldNotContain("install the .NET SDK");
        }

        [Fact]
        public void Should_Keep_The_Install_Advice_When_No_Directory_Failed()
        {
            var message = Message();

            message.ShouldContain("install the .NET SDK");
            message.ShouldContain("'dotnet' is on PATH");
        }
    }

    public class ThreadSafetyTests : MSBuildServiceTests
    {
        [Fact]
        public void Should_Handle_Multiple_Service_Instances()
        {
            // Arrange
            var logger1 = A.Fake<ILogger<MSBuildService>>();
            var logger2 = A.Fake<ILogger<MSBuildService>>();
            var service1 = new MSBuildService(logger1);
            var service2 = new MSBuildService(logger2);

            // Act & Assert
            Should.NotThrow(() =>
            {
                service1.EnsureMSBuildRegistered();
                service2.EnsureMSBuildRegistered();
            });
        }

        [Fact]
#pragma warning disable xUnit1051 // TestContext.Current not available in xUnit 3
        public void Should_Be_Thread_Safe()
        {
            // Arrange
            var tasks = new List<Task>();

            // Act
            for (int i = 0; i < 10; i++)
            {
                tasks.Add(Task.Run(() =>
                {
                    var logger = A.Fake<ILogger<MSBuildService>>();
                    var service = new MSBuildService(logger);
                    service.EnsureMSBuildRegistered();
                    service.CreateWorkspace();
                }));
            }

            // Assert
            Should.NotThrow(async () => await Task.WhenAll(tasks));
        }
    }
}
