using System.Text;
using FakeItEasy;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using RoselineMCP.Services;
using Shouldly;

namespace RoselineMCP.Tests.Services;

/// <summary>
/// Integration tests for <see cref="CodeEditService"/> that run the real Roslyn edit/rename logic
/// against in-memory <see cref="AdhocWorkspace"/> projects, plus one on-disk apply test proving the
/// write path only touches files when <c>previewOnly</c> is explicitly false.
/// </summary>
public class CodeEditServiceTests
{
    private static CodeEditService CreateService(AdhocWorkspace workspace, Project project)
    {
        var loader = AdhocProjectBuilder.FakeLoaderFor(workspace, project);
        return new CodeEditService(
            A.Fake<ILogger<CodeEditService>>(),
            loader,
            new DiffService(),
            new VerificationService(A.Fake<ILogger<VerificationService>>(), DiagnosticComputationService.CompilerOnly));
    }

    private static CodeEditService CreateService(string projectName, params (string Name, string Code)[] files)
    {
        var (workspace, project) = AdhocProjectBuilder.Create(projectName, files);
        return CreateService(workspace, project);
    }

    [Fact]
    public async Task EditMember_Replace_Produces_Diff_Without_Writing()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } }"));

        var result = await service.EditMemberAsync(
            "Demo", "Add", "replace", "public int Add(int a, int b) { return a + b + 0; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Operation.ShouldBe("replace");
        result.PreviewOnly.ShouldBeTrue();
        result.Applied.ShouldBeFalse();
        result.Patch.ShouldNotBeNullOrEmpty();
        result.ChangedFiles.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task EditMember_Add_Inserts_New_Member()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } }"));

        var result = await service.EditMemberAsync(
            "Demo", "Calc", "add", "public int Zero() { return 0; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Operation.ShouldBe("add");
        result.Patch.ShouldContain("Zero");
    }

    /// <summary>
    /// The behavioural half of the <c>edit_member</c> confirmation wording (#154). The prompt claims
    /// two things about the write, and the protocol tests can only pin the sentence — with a faked
    /// service they would stay green if this method ever grew a multi-file write. Both claims are
    /// asserted here against the real Roslyn path:
    /// <list type="number">
    /// <item>exactly one file is rewritten, which is why the prompt says so rather than naming the
    /// resolved target as if it were the scope; and</item>
    /// <item>that file is <em>not</em> bounded by the project the caller named — the anchor is
    /// <c>App</c>, which does not reference <c>Lib</c>, and the write still lands in <c>Lib</c>.
    /// That is why the prompt says the declaration is "anywhere in the code loaded from" the target
    /// rather than "in" it: <c>ProjectLoader</c> opens the containing solution and
    /// <c>SymbolResolver</c> searches every project in it.</item>
    /// </list>
    /// </summary>
    [Fact]
    public async Task EditMember_Writes_One_File_Which_May_Be_Outside_The_Anchor_Project()
    {
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
            [
                ("App", [("App.cs", "namespace AppNs { public class AppRoot { } }")]),
                ("Lib", [("Widget.cs", "namespace LibNs { public class Widget { public int Value; } }")])
            ],
            solutionFileName: "Everything.sln");
        var service = CreateService(workspace, anchor);

        var result = await service.EditMemberAsync(
            "App", "LibNs.Widget.Value", "delete", newSource: null,
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.ChangedFiles.ShouldHaveSingleItem();
        result.ChangedFiles[0].ShouldBe("Lib/Widget.cs");
    }

    [Fact]
    public async Task EditMember_Delete_Removes_Member()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } public int Sub(int a, int b) { return a - b; } }"));

        var result = await service.EditMemberAsync(
            "Demo", "Sub", "delete", null, previewOnly: true, cancellationToken: CancellationToken.None);

        result.Operation.ShouldBe("delete");
        result.Patch.ShouldContain("Sub");
    }

    [Fact]
    public async Task EditMember_Delete_Field_Removes_Whole_Declaration()
    {
        var service = CreateService("Demo", ("Foo.cs",
            "public class Foo { private int _counter; public int Value() { return 0; } }"));

        var result = await service.EditMemberAsync(
            "Demo", "_counter", "delete", null, previewOnly: true, cancellationToken: CancellationToken.None);

        result.Operation.ShouldBe("delete");
        result.Patch.ShouldContain("_counter");
        // Must not leave a dangling `private int ;` — the whole field declaration is removed.
        result.Patch.ShouldNotContain("private int ;");
    }

    [Fact]
    public async Task EditMember_Delete_One_Of_Several_Fields_Keeps_The_Others()
    {
        var service = CreateService("Demo", ("Foo.cs",
            "public class Foo { private int _a, _b; }"));

        var result = await service.EditMemberAsync(
            "Demo", "_a", "delete", null, previewOnly: true, cancellationToken: CancellationToken.None);

        result.Patch.ShouldNotBeNullOrEmpty();
        result.Patch.ShouldNotContain("private int ;");
    }

    [Fact]
    public async Task EditMember_Replace_Field_Produces_Diff()
    {
        var service = CreateService("Demo", ("Foo.cs",
            "public class Foo { private int _x = 1; }"));

        var result = await service.EditMemberAsync(
            "Demo", "_x", "replace", "private int _x = 2;", previewOnly: true, cancellationToken: CancellationToken.None);

        result.Operation.ShouldBe("replace");
        result.Patch.ShouldContain("2");
    }

    [Fact]
    public async Task EditMember_Replace_Keeps_New_Doc_Comment_From_NewSource()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc {\n    /// <summary>Old.</summary>\n    public int Add(int a, int b) { return a + b; }\n}"));

        var result = await service.EditMemberAsync(
            "Demo", "Add", "replace",
            "/// <summary>New and improved.</summary>\npublic int Add(int a, int b) { return a + b; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Patch.ShouldContain("New and improved");
    }

    [Fact]
    public async Task EditMember_Invalid_NewSource_Throws_ArgumentException()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } }"));

        await Should.ThrowAsync<ArgumentException>(() => service.EditMemberAsync(
            "Demo", "Add", "replace", "public int (((", previewOnly: true, cancellationToken: CancellationToken.None));
    }

    [Fact]
    public async Task EditMember_Add_To_Non_Type_Throws_ArgumentException()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } }"));

        await Should.ThrowAsync<ArgumentException>(() => service.EditMemberAsync(
            "Demo", "Add", "add", "public int X() => 1;", previewOnly: true, cancellationToken: CancellationToken.None));
    }

    private const string WidgetWithOneConstructor =
        "namespace Demo;\npublic class Widget\n{\n    private int _x;\n    public Widget() { _x = 1; }\n    public int Get() => _x;\n}";

    [Theory]
    [InlineData("Widget.Widget")]
    [InlineData("Demo.Widget.Widget")]
    [InlineData("Widget..ctor")]
    [InlineData("Widget.#ctor")]
    public async Task EditMember_Replace_Type_Dot_Type_Targets_The_Constructor(string symbol)
    {
        var service = CreateService("Demo", ("Widget.cs", WidgetWithOneConstructor));

        var result = await service.EditMemberAsync(
            "Demo", symbol, "replace", "public Widget() { _x = 2; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Target.ShouldBe("Demo.Widget.Widget");
        result.Patch.ShouldContain("-    public Widget() { _x = 1; }");
        result.Patch.ShouldNotContain("-public class Widget");
        (result.Verification!.Introduced ?? []).ShouldBeEmpty();
    }

    [Fact]
    public async Task EditMember_Replace_Type_Dot_Type_With_Several_Constructors_Is_Ambiguous()
    {
        var service = CreateService("Demo", ("Widget.cs",
            "namespace Demo;\npublic class Widget\n{\n    public Widget() { }\n    public Widget(int x) { }\n}"));

        var ex = await Should.ThrowAsync<ArgumentException>(() => service.EditMemberAsync(
            "Demo", "Widget.Widget", "replace", "public Widget() { }", previewOnly: true, cancellationToken: CancellationToken.None));
        ex.Message.ShouldContain("Demo.Widget.Widget(int)");

        var result = await service.EditMemberAsync(
            "Demo", "Widget.Widget(int)", "replace", "public Widget(int x) { _ = x; }",
            previewOnly: true, cancellationToken: CancellationToken.None);
        result.Patch.ShouldContain("+    public Widget(int x) { _ = x; }");
    }

    [Fact]
    public async Task EditMember_Type_Dot_Type_Without_A_Declared_Constructor_Is_Not_Found_Never_The_Type()
    {
        var service = CreateService("Demo", ("Widget.cs", "namespace Demo;\npublic class Widget { public int Get() => 1; }"));

        var ex = await Should.ThrowAsync<KeyNotFoundException>(() => service.EditMemberAsync(
            "Demo", "Widget.Widget", "replace", "public Widget() { }",
            previewOnly: true, allowIntroducedErrors: true, cancellationToken: CancellationToken.None));
        ex.Message.ShouldContain("constructor");
    }

    [Fact]
    public async Task EditMember_Namespace_And_Type_Sharing_A_Name_Still_Resolve_To_The_Type()
    {
        var service = CreateService("Demo", ("Widget.cs", "namespace Widget;\npublic class Widget { public int Get() => 1; }"));

        var result = await service.EditMemberAsync(
            "Demo", "Widget.Widget", "replace", "public class Widget { public int Get() => 2; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Target.ShouldBe("Widget.Widget");
    }

    [Fact]
    public async Task EditMember_Replace_Of_A_Type_With_A_Member_Is_Refused_Even_With_AllowIntroducedErrors()
    {
        var service = CreateService("Demo", ("Widget.cs", WidgetWithOneConstructor));

        var ex = await Should.ThrowAsync<ArgumentException>(() => service.EditMemberAsync(
            "Demo", "Demo.Widget", "replace", "public Widget() { _x = 2; }",
            previewOnly: false, allowIntroducedErrors: true, cancellationToken: CancellationToken.None));
        ex.Message.ShouldContain("would delete the whole type");
    }

    [Theory]
    [InlineData("\n", "add", "Options", "public int B { get; set; }")]
    [InlineData("\n", "add", "Options", "public int B()\r\n{\r\n    return 1;\r\n}")]
    [InlineData("\n", "replace", "A", "public int A\r\n{\r\n    get;\r\n    set;\r\n}")]
    [InlineData("\r\n", "add", "Options", "public int B()\n{\n    return 1;\n}")]
    [InlineData("\r\n", "replace", "A", "public int A\n{\n    get;\n    set;\n}")]
    public async Task EditMember_Writes_The_Line_Ending_The_File_Already_Uses(
        string eol, string operation, string symbol, string newSource)
    {
        var code = "namespace Demo;\n\npublic class Options\n{\n    public int A { get; set; }\n}\n".Replace("\n", eol);

        var (result, onDisk) = await RunAgainstDiskAsync(code, service => service.EditMemberAsync(
            "Demo", symbol, operation, newSource, previewOnly: false, cancellationToken: CancellationToken.None),
            fileName: "Options.cs");

        result.Applied.ShouldBeTrue();
        var crlf = onDisk.Split("\r\n").Length - 1;
        var lf = onDisk.Split('\n').Length - 1;
        if (eol == "\n")
        {
            crlf.ShouldBe(0, onDisk);
        }
        else
        {
            lf.ShouldBe(crlf, onDisk);
        }
    }

    private const string OptionsClass =
        "namespace Demo;\n\npublic class Options\n{\n    public int A { get; set; }\n}\n";

    [Fact]
    public async Task EditMember_Add_Keeps_The_Doc_Comment_That_Leads_NewSource()
    {
        var service = CreateService("Demo", ("Options.cs", OptionsClass));

        var result = await service.EditMemberAsync(
            "Demo", "Options", "add",
            "    /// <summary>\n    /// Maps a unit.\n    /// </summary>\n    public int B { get; set; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Patch!.ReplaceLineEndings("\n").ShouldContain("+    /// <summary>\n+    /// Maps a unit.\n+    /// </summary>\n+    public int B { get; set; }");
    }

    [Theory]
    [InlineData("    private int Send(\n        int method,\n        string uri)\n    {\n        return method;\n    }")]
    [InlineData("private int Send(\n    int method,\n    string uri)\n{\n    return method;\n}")]
    [InlineData("    /// <summary>Sends.</summary>\n    private int Send(\n        int method,\n        string uri)\n    {\n        return method;\n    }")]
    public async Task EditMember_Add_Keeps_A_Multi_Line_Parameter_List_One_Level_In(string newSource)
    {
        var service = CreateService("Demo", ("Options.cs", OptionsClass));

        var result = await service.EditMemberAsync(
            "Demo", "Options", "add", newSource, previewOnly: true, cancellationToken: CancellationToken.None);

        result.Patch!.ReplaceLineEndings("\n").ShouldContain("+    private int Send(\n+        int method,\n+        string uri)\n+    {\n+        return method;\n+    }");
    }

    private const string ClientClass =
        "namespace Demo;\n\npublic class Client\n{\n    public int Post(int x)\n    {\n        return x;\n    }\n\n    public int Get() => 0;\n}\n";

    [Fact]
    public async Task EditMember_Replace_With_Several_Members_Replaces_The_Target_And_Inserts_The_Rest_After_It()
    {
        var service = CreateService("Demo", ("Client.cs", ClientClass));

        var result = await service.EditMemberAsync(
            "Demo", "Client.Post", "replace",
            "    public int Post(int x)\n    {\n        return Delete(x) + 1;\n    }\n\n    /// <summary>Deletes.</summary>\n    public int Delete(int x) => -x;",
            previewOnly: true, cancellationToken: CancellationToken.None);

        (result.Verification!.Introduced ?? []).ShouldBeEmpty();
        result.Patch!.ReplaceLineEndings("\n").ShouldContain(
            "-        return x;\n+        return Delete(x) + 1;\n     }\n+\n+    /// <summary>Deletes.</summary>\n+    public int Delete(int x) => -x;\n \n     public int Get() => 0;");
    }

    [Fact]
    public async Task EditMember_Add_Accepts_Several_Members()
    {
        var service = CreateService("Demo", ("Client.cs", ClientClass));

        var result = await service.EditMemberAsync(
            "Demo", "Client", "add", "public int A() => 1;\npublic int B() => 2; // last",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.Patch!.ReplaceLineEndings("\n").ShouldContain("+\n+    public int A() => 1;\n+\n+    public int B() => 2; // last\n }");
    }

    [Fact]
    public async Task EditMember_NewSource_That_Is_Not_A_Member_Still_Reports_A_Syntax_Error()
    {
        var service = CreateService("Demo", ("Client.cs", ClientClass));

        var ex = await Should.ThrowAsync<ArgumentException>(() => service.EditMemberAsync(
            "Demo", "Client.Post", "replace", "public int Post(int x) { return x; } }", previewOnly: true, cancellationToken: CancellationToken.None));
        ex.Message.ShouldContain("syntax error");
    }

    [Fact]
    public async Task RenameSymbol_Preview_Produces_Diff_Without_Writing()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } public int Twice(int x) { return Add(x, x); } }"));

        var result = await service.RenameSymbolAsync("Demo", "Add", "Sum", previewOnly: true, cancellationToken: CancellationToken.None);

        result.NewName.ShouldBe("Sum");
        result.PreviewOnly.ShouldBeTrue();
        result.Applied.ShouldBeFalse();
        result.Patch.ShouldContain("Sum");
        result.ChangedFiles.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task RenameSymbol_Reports_The_Lines_Still_Holding_The_Old_Name()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc\n{\n    // Add is documented here\n    public int Add(int a, int b) { return a + b; }\n}\npublic class AddTests { }"));

        var result = await service.RenameSymbolAsync("Demo", "Calc.Add", "Sum", previewOnly: true, cancellationToken: CancellationToken.None);

        result.OldNameMentions.ShouldBe(["Calc.cs:3: // Add is documented here", "Calc.cs:6: public class AddTests { }"]);
    }

    [Fact]
    public async Task RenameSymbol_Resolves_Symbol_In_Unreferenced_Sibling_Project()
    {
        // The anchor project (App) does not reference Lib — resolution must still find Lib's
        // Widget because the whole solution is searched, not just the anchor.
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
        [
            ("App", [("App.cs", "namespace AppNs { public class AppRoot { } }")]),
            ("Lib", [("Widget.cs", "namespace LibNs { public class Widget { } }")])
        ]);
        var service = CreateService(workspace, anchor);

        var result = await service.RenameSymbolAsync("App", "Widget", "Gadget", previewOnly: true, cancellationToken: CancellationToken.None);

        result.NewName.ShouldBe("Gadget");
        result.Patch.ShouldContain("Gadget");
        result.ChangedFiles.ShouldNotBeEmpty();
    }

    /// <summary>
    /// Emitted paths use the same base the navigation tools and ApplyFixes use — the directory of
    /// <c>resolvedPath</c> — so the same file has one canonical path across every tool's output.
    /// Pinned against a multi-project solution whose FilePath is set (mirroring an MSBuild-loaded
    /// .sln), where that base is the solution root; the <c>.csproj</c>-answered case is pinned by
    /// the #181 tests at the end of this file.
    /// </summary>
    [Fact]
    public async Task RenameSymbol_Paths_Are_Solution_Root_Relative_In_Multi_Project_Solution()
    {
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
            [
                ("App", [("App.cs", "namespace AppNs { public class AppRoot { } }")]),
                ("Lib", [("Widget.cs", "namespace LibNs { public class Widget { } }")])
            ],
            solutionFileName: "Everything.sln");
        var service = CreateService(workspace, anchor);

        var result = await service.RenameSymbolAsync("App", "Widget", "Gadget", previewOnly: true, cancellationToken: CancellationToken.None);

        // The changed file lives in the sibling Lib project; its path is relative to the
        // solution root (not the anchor project directory) and uses forward slashes.
        result.ChangedFiles.ShouldBe(["Lib/Widget.cs"]);
        result.Patch.ShouldContain("a/Lib/Widget.cs");
        result.Patch.ShouldContain("b/Lib/Widget.cs");
    }

    [Fact]
    public async Task EditMember_Paths_Are_Solution_Root_Relative_In_Multi_Project_Solution()
    {
        var (workspace, anchor) = AdhocProjectBuilder.CreateSolution(
            [
                ("App", [("Calc.cs", "namespace AppNs { public class Calc { public int Add(int a, int b) { return a + b; } } }")]),
                ("Lib", [("Widget.cs", "namespace LibNs { public class Widget { } }")])
            ],
            solutionFileName: "Everything.sln");
        var service = CreateService(workspace, anchor);

        var result = await service.EditMemberAsync(
            "App", "Add", "replace", "public int Add(int a, int b) { return a + b + 1; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.ChangedFiles.ShouldBe(["App/Calc.cs"]);
        result.Patch.ShouldContain("a/App/Calc.cs");
    }

    [Fact]
    public async Task RenameSymbol_Reports_Strictly_Increasing_Progress()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } public int Twice(int x) { return Add(x, x); } }"));

        var reports = new List<ProgressNotificationValue>();
        var progress = A.Fake<IProgress<ProgressNotificationValue>>();
        A.CallTo(() => progress.Report(A<ProgressNotificationValue>._))
            .Invokes((ProgressNotificationValue v) => reports.Add(v));

        await service.RenameSymbolAsync("Demo", "Add", "Sum", previewOnly: true, progress: progress, cancellationToken: CancellationToken.None);

        // The load/resolve/rename phases each report progress, and the value must strictly increase
        // (MCP requirement).
        reports.Count.ShouldBeGreaterThanOrEqualTo(3);
        for (var i = 1; i < reports.Count; i++)
        {
            reports[i].Progress.ShouldBeGreaterThan(reports[i - 1].Progress);
        }
    }

    [Fact]
    public async Task RenameSymbol_Invalid_Identifier_Throws_ArgumentException()
    {
        var service = CreateService("Demo", ("Calc.cs",
            "public class Calc { public int Add(int a, int b) { return a + b; } }"));

        await Should.ThrowAsync<ArgumentException>(
            () => service.RenameSymbolAsync("Demo", "Add", "123bad", previewOnly: true, cancellationToken: CancellationToken.None));
    }

    [Fact]
    public async Task RenameSymbol_Apply_Writes_Updated_File_To_Disk()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-edit-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);
        var code = "public class Calc { public int Add(int a, int b) { return a + b; } public int Twice(int x) { return Add(x, x); } }";
        var filePath = Path.Combine(baseDirectory, "Calc.cs");
        await File.WriteAllTextAsync(filePath, code);

        try
        {
            var (workspace, project) = AdhocProjectBuilder.Create("Demo", [("Calc.cs", code)], baseDirectory);
            var service = CreateService(workspace, project);

            var result = await service.RenameSymbolAsync("Demo", "Add", "Sum", previewOnly: false, cancellationToken: CancellationToken.None);

            result.Applied.ShouldBeTrue();
            var updated = await File.ReadAllTextAsync(filePath);
            updated.ShouldContain("Sum");
            updated.ShouldNotContain("Add");
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Runs an on-disk apply scenario against a file written (and loaded) with the given encoding
    /// and returns the resulting raw bytes, so each write path can assert the encoding survived.
    /// </summary>
    private static async Task<byte[]> RunApplyAsync(
        Encoding encoding,
        Func<CodeEditService, Task> applyAsync)
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-edit-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);
        var code = "public class Calc { public int Add(int a, int b) { return a + b; } public int Twice(int x) { return Add(x, x); } }";
        var filePath = Path.Combine(baseDirectory, "Calc.cs");
        await File.WriteAllTextAsync(filePath, code, encoding);

        try
        {
            var (workspace, project) = AdhocProjectBuilder.Create("Demo", [("Calc.cs", code)], baseDirectory, encoding);
            var service = CreateService(workspace, project);

            await applyAsync(service);

            return await File.ReadAllBytesAsync(filePath);
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task EditMember_Apply_Preserves_Utf8_Bom()
    {
        var bytes = await RunApplyAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), async service =>
        {
            var result = await service.EditMemberAsync(
                "Demo", "Add", "replace", "public int Add(int a, int b) { return a + b + 1; }",
                previewOnly: false, cancellationToken: CancellationToken.None);
            result.Applied.ShouldBeTrue();
        });

        bytes.Take(3).ShouldBe(Utf8Bom, customMessage: "the UTF-8 BOM must be preserved on write");
        Encoding.UTF8.GetString(bytes).ShouldContain("a + b + 1");
    }

    [Fact]
    public async Task RenameSymbol_Apply_Preserves_Utf8_Bom()
    {
        var bytes = await RunApplyAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), async service =>
        {
            var result = await service.RenameSymbolAsync(
                "Demo", "Add", "Sum", previewOnly: false, cancellationToken: CancellationToken.None);
            result.Applied.ShouldBeTrue();
        });

        bytes.Take(3).ShouldBe(Utf8Bom, customMessage: "the UTF-8 BOM must be preserved on write");
        Encoding.UTF8.GetString(bytes).ShouldContain("Sum");
    }

    [Fact]
    public async Task RenameSymbol_Apply_Preserves_Utf16_Encoding()
    {
        var bytes = await RunApplyAsync(Encoding.Unicode, async service =>
        {
            var result = await service.RenameSymbolAsync(
                "Demo", "Add", "Sum", previewOnly: false, cancellationToken: CancellationToken.None);
            result.Applied.ShouldBeTrue();
        });

        // UTF-16 LE byte order mark — the file must not have been re-encoded as UTF-8.
        bytes.Take(2).ShouldBe([(byte)0xFF, (byte)0xFE], customMessage: "the UTF-16 LE BOM must be preserved on write");
        Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2).ShouldContain("Sum");
    }

    /// <summary>
    /// The write tools are where a wrong checkout costs the most — an edit lands in the main
    /// checkout while the agent believes it is in an isolated worktree. The absolute resolved path
    /// is the only field that distinguishes them, so both write payloads must carry it.
    /// </summary>
    [Fact]
    public async Task EditMember_ReportsTheResolvedProjectPath_InPreview()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "roseline-tests", Guid.NewGuid().ToString("n"));
        var (workspace, project) = AdhocProjectBuilder.Create(
            "Acme", [("A.cs", "public class Widget { public int X => 1; }")], baseDir);
        using (workspace)
        {
            var service = CreateService(workspace, project);

            var response = await service.EditMemberAsync(
                null, "Widget.X", "replace", "public int X => 2;", previewOnly: true, cancellationToken: CancellationToken.None);

            response.ResolvedPath.ShouldBe(Path.Combine(baseDir, "Acme.csproj"));
        }
    }

    [Fact]
    public async Task RenameSymbol_ReportsTheResolvedProjectPath_InPreview()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "roseline-tests", Guid.NewGuid().ToString("n"));
        var (workspace, project) = AdhocProjectBuilder.Create(
            "Acme", [("A.cs", "public class Widget { public int X => 1; }")], baseDir);
        using (workspace)
        {
            var service = CreateService(workspace, project);

            var response = await service.RenameSymbolAsync(
                null, "Widget.X", "Y", previewOnly: true, cancellationToken: CancellationToken.None);

            response.ResolvedPath.ShouldBe(Path.Combine(baseDir, "Acme.csproj"));
        }
    }

    // ---------------------------------------------------------------------------------------
    // Compile verification (#133): no write may introduce a compiler error.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a scenario against a real on-disk file and hands back what the file holds afterwards, so
    /// "was it refused?" can be answered by the disk rather than by the response alone.
    /// </summary>
    private static async Task<(T Result, string OnDisk)> RunAgainstDiskAsync<T>(
        string code,
        Func<CodeEditService, Task<T>> run,
        string fileName = "Calc.cs")
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-verify-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);
        var filePath = Path.Combine(baseDirectory, fileName);
        await File.WriteAllTextAsync(filePath, code);

        try
        {
            var (workspace, project) = AdhocProjectBuilder.Create("Demo", [(fileName, code)], baseDirectory);
            using (workspace)
            {
                var result = await run(CreateService(workspace, project));
                return (result, await File.ReadAllTextAsync(filePath));
            }
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    private const string CleanCalc = "public class Calc { public int Add(int a, int b) { return a + b; } }";

    [Fact]
    public async Task EditMember_Refuses_An_Edit_That_Introduces_A_Compiler_Error()
    {
        // Arrange + Act — an explicit opt-in to write, on an edit that does not compile.
        var (result, onDisk) = await RunAgainstDiskAsync(CleanCalc, service => service.EditMemberAsync(
            "Demo", "Add", "replace", "public int Add(int a, int b) { return Missing.Thing(); }",
            previewOnly: false, cancellationToken: CancellationToken.None));

        // Assert — the call succeeds and says so plainly: it did not apply.
        result.Applied.ShouldBeFalse();
        result.Verification.ShouldNotBeNull();
        result.Verification.Introduced.ShouldNotBeNull();
        result.Verification.Introduced.ShouldContain(d => d.Id == "CS0103");
        result.Patch.ShouldNotBeNullOrEmpty();
        result.Notes.ShouldContain(n => n.Contains("compiler error", StringComparison.OrdinalIgnoreCase));

        // …and nothing reached disk. This is the whole promise.
        onDisk.ShouldBe(CleanCalc);
    }

    [Fact]
    public async Task EditMember_Writes_A_Breaking_Edit_When_AllowIntroducedErrors_Is_Set()
    {
        var (result, onDisk) = await RunAgainstDiskAsync(CleanCalc, service => service.EditMemberAsync(
            "Demo", "Add", "replace", "public int Add(int a, int b) { return Missing.Thing(); }",
            previewOnly: false, allowIntroducedErrors: true, cancellationToken: CancellationToken.None));

        result.Applied.ShouldBeTrue();
        result.Verification!.Introduced.ShouldNotBeNull();
        onDisk.ShouldContain("Missing.Thing()");
    }

    [Fact]
    public async Task EditMember_Writes_A_Clean_Edit_To_A_Project_That_Is_Already_Broken()
    {
        // The gate is `introduced`, never `compiles` — otherwise RoselineMCP would be unusable on
        // exactly the branches an agent is sent to repair.
        const string broken = "public class Calc { public int Add(int a, int b) { return a + b; } public int Bad() { return Missing.Thing(); } }";

        var (result, onDisk) = await RunAgainstDiskAsync(broken, service => service.EditMemberAsync(
            "Demo", "Add", "replace", "public int Add(int a, int b) { return a + b + 1; }",
            previewOnly: false, cancellationToken: CancellationToken.None));

        result.Applied.ShouldBeTrue();
        result.Verification!.Compiles.ShouldBe(false);
        result.Verification.Introduced.ShouldBeNull();
        result.Verification.Preexisting.ShouldBe(1);
        onDisk.ShouldContain("a + b + 1");
    }

    [Fact]
    public async Task EditMember_Truncates_The_Refusal_To_Max_And_Reports_What_It_Dropped()
    {
        // A broken edit can produce thousands of binding errors; unbounded, the refusal would cost
        // more tokens than the `dotnet build` output it replaces.
        var body = string.Join(" ", Enumerable.Range(0, 5).Select(i => $"Missing{i}.Thing();"));

        var (result, _) = await RunAgainstDiskAsync(CleanCalc, service => service.EditMemberAsync(
            "Demo", "Add", "replace", $"public int Add(int a, int b) {{ {body} return a + b; }}",
            previewOnly: false, max: 2, cancellationToken: CancellationToken.None));

        result.Applied.ShouldBeFalse();
        result.Verification!.Introduced!.Count.ShouldBe(2);
        result.Verification.Omitted.ShouldBe(3);
    }

    [Fact]
    public async Task EditMember_Preview_Reports_The_Verdict_Without_Refusing_Anything()
    {
        var service = CreateService("Demo", ("Calc.cs", CleanCalc));

        var result = await service.EditMemberAsync(
            "Demo", "Add", "replace", "public int Add(int a, int b) { return a + b + 1; }",
            previewOnly: true, cancellationToken: CancellationToken.None);

        result.PreviewOnly.ShouldBeTrue();
        result.Applied.ShouldBeFalse();
        result.Verification.ShouldNotBeNull();
        result.Verification.Compiles.ShouldBe(true);
        result.Verification.Introduced.ShouldBeNull();
    }

    private const string BreakingChainCore = "namespace CoreNs { public interface IThing { int Value(); } }";

    private const string BreakingChainWeb =
        "namespace WebNs { using CoreNs; public class Impl : IThing { public int Value() => 1; public int Amount() => 2; } }";

    /// <summary>Core declares IThing.Value; Web implements it and already has an Amount.</summary>
    private static (AdhocWorkspace Workspace, Project Anchor) CreateBreakingChain(string? baseDirectory = null) =>
        AdhocProjectBuilder.CreateSolution(
            [
                ("Core", [("IThing.cs", BreakingChainCore)]),
                ("Web", [("Impl.cs", BreakingChainWeb)])
            ],
            projectReferences: [("Web", "Core")],
            baseDirectory: baseDirectory,
            solutionFileName: "Chain.sln");

    [Fact]
    public async Task RenameSymbol_Refuses_A_Rename_That_Breaks_A_Downstream_Project()
    {
        // Web implements Core's IThing and already has an `Amount`. Renaming IThing.Value to Amount
        // renames the implementation too, colliding with the existing member — CS0111 in Web, a
        // project the caller never named. Roslyn's renamer cannot qualify its way out of a
        // member-name collision the way it can out of a type-name one (measured), so this is a break
        // that really reaches disk. It is the failure a file-scoped or project-scoped gate cannot
        // see, and the one agents actually make.
        var (workspace, anchor) = CreateBreakingChain();
        using var _ = workspace;
        var service = CreateService(workspace, anchor);

        var result = await service.RenameSymbolAsync(
            "Core", "CoreNs.IThing.Value", "Amount", previewOnly: false, cancellationToken: CancellationToken.None);

        result.Applied.ShouldBeFalse();
        result.Verification.ShouldNotBeNull();
        result.Verification.Introduced.ShouldNotBeNull();
        result.Verification.Introduced.ShouldContain(d => d.Project == "Web");
        result.Verification.Scope.ShouldNotBeNull();
        result.Verification.Scope.ShouldContain("Web");
        // The diff still comes back: a refusal must be more informative than a decline, not less.
        result.Patch.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task RenameSymbol_Allows_A_Downstream_Break_When_AllowIntroducedErrors_Is_Set()
    {
        // The escape hatch, proven against the disk: the same rename the previous test refuses must
        // actually land when the caller takes responsibility for it.
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-verify-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(Path.Combine(baseDirectory, "Core"));
        Directory.CreateDirectory(Path.Combine(baseDirectory, "Web"));
        var corePath = Path.Combine(baseDirectory, "Core", "IThing.cs");
        var webPath = Path.Combine(baseDirectory, "Web", "Impl.cs");
        await File.WriteAllTextAsync(corePath, BreakingChainCore);
        await File.WriteAllTextAsync(webPath, BreakingChainWeb);

        try
        {
            var (workspace, anchor) = CreateBreakingChain(baseDirectory);
            using var _ = workspace;
            var service = CreateService(workspace, anchor);

            var result = await service.RenameSymbolAsync(
                "Core", "CoreNs.IThing.Value", "Amount", previewOnly: false, allowIntroducedErrors: true,
                cancellationToken: CancellationToken.None);

            result.Applied.ShouldBeTrue();
            result.Verification!.Introduced.ShouldNotBeNull();
            result.Notes.ShouldNotContain(n => n.StartsWith("Refused:", StringComparison.Ordinal));
            (await File.ReadAllTextAsync(corePath)).ShouldContain("int Amount();");
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    /// <summary>
    /// Pins the <b>documented boundary</b>, not a guarantee the implementation makes. Both multi-file
    /// writers apply changes file by file, so a failure partway through leaves some files written and
    /// some not. The honest promise is "the verified change set compiles, and no refused edit is ever
    /// written" — never "the working tree always compiles after any outcome". If this test ever starts
    /// failing because the write became atomic, that is a promise upgrade: change `docs/API.md` first.
    /// </summary>
    [Fact]
    public async Task RenameSymbol_Multi_File_Write_Is_Not_Atomic()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-verify-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);

        const string widget = "public class Widget { public int Value() { return 1; } }";
        const string consumer = "public class Consumer { public int Use() { return new Widget().Value(); } }";
        var widgetPath = Path.Combine(baseDirectory, "Widget.cs");
        var consumerPath = Path.Combine(baseDirectory, "Consumer.cs");
        await File.WriteAllTextAsync(widgetPath, widget);
        await File.WriteAllTextAsync(consumerPath, consumer);

        try
        {
            var (workspace, project) = AdhocProjectBuilder.Create(
                "Demo", [("Widget.cs", widget), ("Consumer.cs", consumer)], baseDirectory);
            using var _ = workspace;
            var service = CreateService(workspace, project);

            // Make the second file unwritable, so the write loop fails partway through.
            File.SetAttributes(consumerPath, FileAttributes.ReadOnly);

            await Should.ThrowAsync<UnauthorizedAccessException>(() => service.RenameSymbolAsync(
                "Demo", "Widget.Value", "Amount", previewOnly: false, cancellationToken: CancellationToken.None));

            // One file changed, the other did not. That is the boundary, stated rather than assumed away.
            (await File.ReadAllTextAsync(widgetPath)).ShouldContain("Amount");
            (await File.ReadAllTextAsync(consumerPath)).ShouldBe(consumer);
        }
        finally
        {
            if (File.Exists(consumerPath))
            {
                File.SetAttributes(consumerPath, FileAttributes.Normal);
            }

            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    private const string UnlistedScratchCalc =
        "namespace ScratchNs { public class Calc { public int Add(int a, int b) { return a + b; } } }";

    /// <summary>
    /// Builds the #151 layout on disk and a <see cref="CodeEditService"/> whose loader reports the
    /// unlisted <c>Scratch.csproj</c> as <c>resolvedPath</c> — what the real loader does once Roslyn
    /// has grafted the project onto the already-open solution.
    /// </summary>
    private static (CodeEditService Service, AdhocWorkspace Workspace, string ScratchCsproj) CreateUnlistedProjectService(
        string baseDirectory)
    {
        var (workspace, scratch, scratchCsproj) = AdhocProjectBuilder.CreateUnlistedProjectSolutionOnDisk(
            baseDirectory,
            [("MainWidget.cs", "namespace MainNs { public class MainWidget { } }")],
            [("Calc.cs", UnlistedScratchCalc)]);
        var loader = AdhocProjectBuilder.FakeLoaderFor(workspace, scratch, scratchCsproj);
        var service = new CodeEditService(
            A.Fake<ILogger<CodeEditService>>(),
            loader,
            new DiffService(),
            new VerificationService(A.Fake<ILogger<VerificationService>>(), DiagnosticComputationService.CompilerOnly));
        return (service, workspace, scratchCsproj);
    }

    /// <summary>
    /// Regression for #181: <c>changedFiles</c> must hang off the directory <c>resolvedPath</c>
    /// names, so combining the two lands on the real file. They diverged for a <c>.csproj</c> not
    /// listed in its ancestor <c>.sln</c> — #151 made <c>resolvedPath</c> report the <c>.csproj</c>
    /// while <c>RelativePath</c> still read <c>Solution.FilePath</c>, the <c>.sln</c> Roslyn grafted
    /// the project onto.
    /// </summary>
    [Fact]
    public async Task EditMember_ChangedFiles_Hang_Off_ResolvedPath_When_Project_Is_Not_In_The_Sln()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-edit-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);

        try
        {
            var (service, workspace, scratchCsproj) = CreateUnlistedProjectService(baseDirectory);
            using var _ = workspace;

            var result = await service.EditMemberAsync(
                scratchCsproj, "Add", "replace", "public int Add(int a, int b) { return a + b + 1; }",
                previewOnly: true, cancellationToken: CancellationToken.None);

            result.ResolvedPath.ShouldBe(scratchCsproj);
            result.ChangedFiles.ShouldBe(["Calc.cs"]);
            result.Patch.ShouldContain("a/Calc.cs");

            var reconstructed = Path.Combine(Path.GetDirectoryName(result.ResolvedPath)!, result.ChangedFiles[0]);
            File.Exists(reconstructed).ShouldBeTrue(
                $"'{reconstructed}' should be the real file on disk, but resolvedPath and the "
                + "changedFiles anchor disagree");
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    /// <summary><see cref="RenameSymbol"/>'s multi-file writer uses the same anchor (#181).</summary>
    [Fact]
    public async Task RenameSymbol_ChangedFiles_Hang_Off_ResolvedPath_When_Project_Is_Not_In_The_Sln()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-edit-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);

        try
        {
            var (service, workspace, scratchCsproj) = CreateUnlistedProjectService(baseDirectory);
            using var _ = workspace;

            var result = await service.RenameSymbolAsync(
                scratchCsproj, "Calc.Add", "Sum", previewOnly: true, cancellationToken: CancellationToken.None);

            result.ResolvedPath.ShouldBe(scratchCsproj);
            result.ChangedFiles.ShouldBe(["Calc.cs"]);

            var reconstructed = Path.Combine(Path.GetDirectoryName(result.ResolvedPath)!, result.ChangedFiles[0]);
            File.Exists(reconstructed).ShouldBeTrue(
                $"'{reconstructed}' should be the real file on disk, but resolvedPath and the "
                + "changedFiles anchor disagree");
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }

    /// <summary>
    /// #199: the <c>verification</c> block travels in the same response as <c>resolvedPath</c> and
    /// is documented to be joinable with it, so its error paths must use the same anchor
    /// <c>changedFiles</c> does. #181 fixed <c>changedFiles</c> and left this one behind — a refusal
    /// naming a file the caller cannot find is the worst place for the two to disagree, because it
    /// is the response an agent reads when it is already lost.
    /// </summary>
    [Fact]
    public async Task EditMember_Verification_Error_Paths_Hang_Off_ResolvedPath_When_Project_Is_Not_In_The_Sln()
    {
        var baseDirectory = Path.Combine(Path.GetTempPath(), "roseline-edit-tests", Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(baseDirectory);

        try
        {
            var (service, workspace, scratchCsproj) = CreateUnlistedProjectService(baseDirectory);
            using var _ = workspace;

            // An edit that does not compile: refused, and the refusal names where the break is.
            var result = await service.EditMemberAsync(
                scratchCsproj, "Add", "replace", "public int Add(int a, int b) { return Missing.Thing(); }",
                previewOnly: true, cancellationToken: CancellationToken.None);

            result.Applied.ShouldBeFalse();
            result.ResolvedPath.ShouldBe(scratchCsproj);
            result.Verification.ShouldNotBeNull();
            var introduced = result.Verification.Introduced.ShouldNotBeNull().ShouldHaveSingleItem();
            introduced.File.ShouldBe("Calc.cs");

            var reconstructed = Path.Combine(Path.GetDirectoryName(result.ResolvedPath)!, introduced.File);
            File.Exists(reconstructed).ShouldBeTrue(
                $"'{reconstructed}' should be the real file on disk, but resolvedPath and the "
                + "verification.errors anchor disagree");
        }
        finally
        {
            Directory.Delete(baseDirectory, recursive: true);
        }
    }
}
