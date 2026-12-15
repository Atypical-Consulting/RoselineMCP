using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using CS = Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using RoselineMCP.Interfaces;
using RoselineMCP.Models;
using ReferenceLocation = RoselineMCP.Models.ReferenceLocation;

namespace RoselineMCP.Services;

/// <summary>
/// Roslyn-backed implementation of <see cref="ICodeNavigationService"/>. Loads the project (and its
/// solution, when present) once per call and answers structural/semantic questions with compact
/// results, so an AI agent can navigate code without reading whole files.
/// </summary>
public class CodeNavigationService : ICodeNavigationService
{
    /// <summary>Hard ceiling on call-graph traversal depth to keep responses bounded.</summary>
    private const int MaxCallGraphDepth = 3;

    private readonly ILogger<CodeNavigationService> _logger;
    private readonly IProjectLoader _projectLoader;

    /// <summary>Initializes a new instance of the <see cref="CodeNavigationService"/>.</summary>
    public CodeNavigationService(ILogger<CodeNavigationService> logger, IProjectLoader projectLoader)
    {
        _logger = logger;
        _projectLoader = projectLoader;
    }

    /// <summary>Rewrites each summary's <see cref="SymbolSummary.File"/> to <paramref name="baseDir"/>-relative.</summary>
    private static void RelativizePaths(IEnumerable<SymbolSummary>? summaries, string? baseDir)
    {
        if (summaries == null) return;
        foreach (var summary in summaries)
        {
            summary.File = SymbolResolver.Relativize(summary.File, baseDir);
        }
    }

    /// <summary>Rewrites each reference's <see cref="ReferenceLocation.File"/> to <paramref name="baseDir"/>-relative.</summary>
    private static void RelativizePaths(IEnumerable<ReferenceLocation>? references, string? baseDir)
    {
        if (references == null) return;
        foreach (var reference in references)
        {
            reference.File = SymbolResolver.Relativize(reference.File, baseDir) ?? reference.File;
        }
    }

    /// <summary>Rewrites each call-graph node's <see cref="CallGraphNode.File"/> (and its children, recursively).</summary>
    private static void RelativizePaths(IEnumerable<CallGraphNode>? nodes, string? baseDir)
    {
        if (nodes == null) return;
        foreach (var node in nodes)
        {
            node.File = SymbolResolver.Relativize(node.File, baseDir);
            RelativizePaths(node.Children, baseDir);
        }
    }

    /// <inheritdoc/>
    public async Task<SymbolSearchResponse> SearchSymbolsAsync(
        string? project,
        string? query,
        string? file,
        string[]? kinds,
        int max,
        CancellationToken cancellationToken = default,
        bool implementations = false,
        string? derivedFrom = null,
        string? text = null)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            // Text search: what no symbol names — a configuration key, a message, a word in a comment.
            using var textLoaded = await _projectLoader.LoadAsync(project, cancellationToken);
            try
            {
                var mentions = await FindTextMentionsAsync(textLoaded, text.Trim(), file, cancellationToken, Math.Max(max, 1) + 1, ignoreCase: true);
                return new SymbolSearchResponse
                {
                    Project = textLoaded.Project.Name,
                    ResolvedPath = textLoaded.ResolvedPath,
                    File = file,
                    TotalFound = mentions.Count,
                    Truncated = mentions.Count > max,
                    TextMentions = mentions.Take(max).ToList()
                };
            }
            catch (Exception ex)
            {
                ResolvedPathStamp.Stamp(ex, textLoaded);
                throw;
            }
        }

        if (!string.IsNullOrWhiteSpace(derivedFrom) && string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(file))
        {
            query = "*";
        }

        if (string.IsNullOrWhiteSpace(query) && string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("Provide a 'query' pattern to search symbols, or a 'file' to outline.");
        }

        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {
            var kindFilter = NormalizeKinds(kinds);

            var requestedFile = file;
            // "GuardService.cs:203" (or a stack trace's ":line 203"): the member enclosing that line.
            int? atLine = null;
            var position = file == null ? null : System.Text.RegularExpressions.Regex.Match(file.Trim(), @"^(.+\.cs):(?:line )?(\d+)$");
            if (position is { Success: true })
            {
                file = position.Groups[1].Value;
                atLine = int.Parse(position.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            }

            // A folder ("src/Interfaces/") is a scope, not a file to outline: search under it.
            var folder = file != null && (file.EndsWith('/') || file.EndsWith('\\') || (file.Contains('/') && Path.GetExtension(file).Length == 0))
                ? file.Replace('\\', '/').TrimStart('.', '/').TrimEnd('/') + "/"
                : null;
            if (folder != null)
            {
                file = null;
                query = string.IsNullOrWhiteSpace(query) ? "*" : query;
            }

            var symbols = file != null
                ? await OutlineFileAsync(loaded.Solution, loaded.Project, file, query, loaded.WorkspaceFailures, cancellationToken)
                : await SearchSolutionAsync(loaded.Solution, loaded.Project, query!, cancellationToken);

            if (folder != null)
            {
                symbols = symbols
                    .Where(s => SymbolResolver.Relativize(SymbolResolver.LocationOf(s).File, loaded.BaseDirectory)
                        ?.StartsWith(folder, StringComparison.OrdinalIgnoreCase) == true)
                    .ToList();
            }

            if (atLine is { } wanted)
            {
                symbols = symbols.Where(s => s.DeclaringSyntaxReferences.Any(r =>
                {
                    var span = r.SyntaxTree.GetLineSpan(r.Span);
                    return span.StartLinePosition.Line + 1 <= wanted && wanted <= span.EndLinePosition.Line + 1;
                })).ToList();
            }

            var filtered = symbols.Where(s => MatchesKinds(s, kindFilter)).ToList();

            if (!string.IsNullOrWhiteSpace(derivedFrom))
            {
                // Matched by name against each type's own base chain and interfaces, so a framework
                // type (System.IDisposable, Stream) works without being a symbol of this solution.
                filtered = filtered.Where(s => s is INamedTypeSymbol t && InheritsFrom(t, derivedFrom.Trim())).ToList();
            }

            var ordered = filtered
                .OrderBy(s => SymbolResolver.LocationOf(s).Line ?? int.MaxValue)
                .ThenBy(s => s.ToDisplayString(SymbolResolver.FullNameFormat), StringComparer.Ordinal)
                .ToList();

            // A single-file outline shares one file and puts accessibility inside each signature, so it
            // returns a lean per-symbol projection; a solution-wide search spans files and needs the
            // full summary (file + fully-qualified name).
            Func<ISymbol, SymbolSummary> toSummary = file != null ? LeanOutlineSummary : SymbolResolver.ToSummary;
            var kept = ordered.Take(Math.Max(1, max)).ToList();
            var capped = kept.Select(toSummary).ToList();
            RelativizePaths(capped, loaded.BaseDirectory);

            if (implementations)
            {
                // One call maps many types to their implementers, instead of one find_implementations each.
                for (var i = 0; i < kept.Count; i++)
                {
                    if (kept[i] is not INamedTypeSymbol type) continue;
                    var found = type.TypeKind == TypeKind.Interface
                        ? await SymbolFinder.FindImplementationsAsync(type, loaded.Solution, transitive: true, projects: null, cancellationToken)
                        : await SymbolFinder.FindDerivedClassesAsync(type, loaded.Solution, transitive: true, projects: null, cancellationToken);
                    // Kind and file travel with each name: "is it a class, and in which project" is
                    // otherwise a second call per implementer.
                    capped[i].Implementations = found.Where(s => s.Locations.Any(l => l.IsInSource))
                        .Select(s => new ImplementerRef
                        {
                            Name = s.Name,
                            Kind = SymbolResolver.KindOf(s),
                            File = SymbolResolver.Relativize(SymbolResolver.LocationOf(s).Item1, loaded.BaseDirectory)
                        })
                        .DistinctBy(r => (r.Name, r.File)).OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
                }
            }

            return new SymbolSearchResponse
            {
                Project = loaded.Project.Name,
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Query = query,
                File = requestedFile,
                Line = atLine is { } n ? await DescribeLineAsync(loaded.Solution, loaded.Project, file!, n, cancellationToken) : null,
                TotalFound = ordered.Count,
                Truncated = ordered.Count > capped.Count,
                Symbols = capped
            };
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Searches the source declarations of every C# project in <paramref name="solution"/> (not just
    /// the <paramref name="anchor"/>), deduplicating the same declaration seen through multiple
    /// project compilations by declaring source location, preferring the anchor's symbol instance.
    /// </summary>
    private static async Task<List<ISymbol>> SearchSolutionAsync(Solution solution, Project anchor, string query, CancellationToken cancellationToken)
    {
        var matcher = BuildNameMatcher(query);
        var results = new List<ISymbol>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in SymbolResolver.OrderedCSharpProjects(solution, anchor))
        {
            var found = await SymbolFinder.FindSourceDeclarationsAsync(project, matcher, SymbolFilter.All, cancellationToken);
            foreach (var symbol in found)
            {
                if (symbol.Locations.Any(l => l.IsInSource) && seen.Add(SymbolResolver.DeclarationKeyOf(symbol)))
                {
                    results.Add(symbol);
                }
            }
        }

        return results;
    }

    /// <summary>
    /// The not-found message. Unchanged on a clean load; when the workspace raised load failures
    /// (#254) appends a bounded summary so a short document set is not mistaken for a bad path.
    /// </summary>
    public static string FileNotFoundMessage(string file, IReadOnlyList<string> workspaceFailures)
    {
        var message = $"File not found in the loaded solution: {file}";
        if (workspaceFailures.Count == 0)
        {
            return message;
        }

        const int maxLength = 200;
        var shown = workspaceFailures.Take(3).Select(m => m.Length <= maxLength ? m : m[..maxLength] + "…");
        return $"{message} (the workspace reported {workspaceFailures.Count} load failure(s): {string.Join(" | ", shown)})";
    }

    /// <summary>
    /// What a stack frame's line says: its text and the members and types it references — the
    /// answer a caller otherwise opens the file for.
    /// </summary>
    private static async Task<LineInfo?> DescribeLineAsync(Solution solution, Project anchor, string file, int line, CancellationToken cancellationToken)
    {
        var document = FindDocument(solution, anchor, file);
        if (document == null) return null;
        var text = await document.GetTextAsync(cancellationToken);
        if (line < 1 || line > text.Lines.Count)
        {
            throw new ArgumentException($"Line {line} is out of range for '{file}' — the file has {text.Lines.Count} lines.");
        }

        var textLine = text.Lines[line - 1];
        var model = await document.GetSemanticModelAsync(cancellationToken);
        var root = await document.GetSyntaxRootAsync(cancellationToken);
        var references = model == null || root == null
            ? new List<string>()
            : root.DescendantNodes(textLine.Span).OfType<SimpleNameSyntax>()
                .Where(n => textLine.Span.Contains(n.SpanStart) && n is not IdentifierNameSyntax { IsVar: true })
                .Select(n => model.GetSymbolInfo(n, cancellationToken).Symbol)
                .Where(s => s is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol or INamedTypeSymbol)
                .Select(s => s is IMethodSymbol { MethodKind: MethodKind.Constructor } ? s.ContainingType : s!)
                .Select(s => s is INamedTypeSymbol || s.ContainingType == null ? s.Name : $"{s.ContainingType.Name}.{s.Name}")
                .Distinct(StringComparer.Ordinal).ToList();

        return new LineInfo { Number = line, Text = textLine.ToString().Trim(), References = references };
    }

    private async Task<List<ISymbol>> OutlineFileAsync(Solution solution, Project anchor, string file, string? query, IReadOnlyList<string> workspaceFailures, CancellationToken cancellationToken)
    {
        var document = FindDocument(solution, anchor, file)
            ?? throw new KeyNotFoundException(FileNotFoundMessage(file, workspaceFailures));

        var model = await document.GetSemanticModelAsync(cancellationToken);
        var root = await document.GetSyntaxRootAsync(cancellationToken);
        if (model == null || root == null)
        {
            return new List<ISymbol>();
        }

        var matcher = string.IsNullOrWhiteSpace(query) ? null : BuildNameMatcher(query);
        var symbols = new List<ISymbol>();

        foreach (var node in root.DescendantNodes())
        {
            foreach (var symbol in DeclaredSymbols(model, node, cancellationToken))
            {
                if (matcher == null || matcher(symbol.Name))
                {
                    symbols.Add(symbol);
                }
            }
        }

        return symbols.Distinct(SymbolEqualityComparer.Default).Cast<ISymbol>().ToList();
    }

    private static IEnumerable<ISymbol> DeclaredSymbols(SemanticModel model, SyntaxNode node, CancellationToken cancellationToken)
    {
        switch (node)
        {
            case BaseFieldDeclarationSyntax field:
                foreach (var variable in field.Declaration.Variables)
                {
                    var symbol = model.GetDeclaredSymbol(variable, cancellationToken);
                    if (symbol != null) yield return symbol;
                }
                break;
            case BaseTypeDeclarationSyntax:
            case DelegateDeclarationSyntax:
            case MethodDeclarationSyntax:
            case ConstructorDeclarationSyntax:
            case PropertyDeclarationSyntax:
            case IndexerDeclarationSyntax:
            case EventDeclarationSyntax:
            case OperatorDeclarationSyntax:
            case EnumMemberDeclarationSyntax:
                var declared = model.GetDeclaredSymbol(node, cancellationToken);
                if (declared != null) yield return declared;
                break;
        }
    }

    /// <summary>Longest type whose full source <c>get_symbol_info</c> returns; beyond it, signatures only.</summary>
    public const int MaxTypeSourceLines = 80;

    private static bool InheritsFrom(INamedTypeSymbol type, string name)
    {
        bool Is(INamedTypeSymbol t) => t.Name == name || t.ToDisplayString(SymbolResolver.FullNameFormat) == name;
        for (var b = type.BaseType; b != null; b = b.BaseType)
        {
            if (Is(b)) return true;
        }

        return type.AllInterfaces.Any(Is);
    }

    /// <inheritdoc/>
    public async Task<SymbolInfoResponse> GetSymbolInfoAsync(
        string? project,
        string symbol,
        bool includeSource,
        CancellationToken cancellationToken = default)
    {
        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {
            var resolved = await SymbolResolver.ResolveOrThrowAsync(loaded.Solution, loaded.Project, symbol, cancellationToken);

            var (file, line) = SymbolResolver.LocationOf(resolved);

            // Optional collections are left null when empty so they're omitted from the JSON instead of
            // costing tokens as "[]" on every member response.
            var modifiers = SymbolResolver.ModifiersOf(resolved);

            var response = new SymbolInfoResponse
            {
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Name = resolved.Name,
                FullName = resolved.ToDisplayString(SymbolResolver.FullNameFormat),
                Kind = SymbolResolver.KindOf(resolved),
                Modifiers = modifiers.Count > 0 ? modifiers : null,
                Signature = resolved.ToDisplayString(SymbolResolver.SignatureFormat),
                Documentation = ExtractSummary(resolved.GetDocumentationCommentXml(cancellationToken: cancellationToken)),
                DefinitionFile = SymbolResolver.Relativize(file, loaded.BaseDirectory),
                DefinitionLine = line
            };

            if (resolved is INamedTypeSymbol namedType)
            {
                var baseTypes = new List<string>();
                for (var baseType = namedType.BaseType; baseType != null && baseType.SpecialType != SpecialType.System_Object; baseType = baseType.BaseType)
                {
                    baseTypes.Add(baseType.ToDisplayString(SymbolResolver.FullNameFormat));
                }

                var interfaces = namedType.Interfaces
                    .Select(i => i.ToDisplayString(SymbolResolver.FullNameFormat))
                    .ToList();

                response.BaseTypes = baseTypes.Count > 0 ? baseTypes : null;
                response.Interfaces = interfaces.Count > 0 ? interfaces : null;

                // A type's members are what a caller asks a type for (its constructor's parameters,
                // its public surface); without them the next step was a file read or a grep.
                var members = namedType.GetMembers()
                    .Where(m => !m.IsImplicitlyDeclared && m is not IMethodSymbol { AssociatedSymbol: not null } && m.Locations.Any(l => l.IsInSource))
                    .OrderBy(m => SymbolResolver.LocationOf(m).Line ?? int.MaxValue)
                    .Select(m => m.ToDisplayString(SymbolResolver.SignatureFormat))
                    .ToList();
                response.Members = members.Count > 0 ? members : null;
            }

            if (includeSource)
            {
                var syntaxRef = resolved.DeclaringSyntaxReferences.FirstOrDefault();
                if (syntaxRef != null)
                {
                    var source = (await syntaxRef.GetSyntaxAsync(cancellationToken)).ToString();
                    var lines = source.AsSpan().Count('\n') + 1;
                    if (resolved is INamedTypeSymbol && lines > MaxTypeSourceLines)
                    {
                        // A whole service class is thousands of tokens the caller rarely wants;
                        // the signatures answer most questions and name what to ask for next.
                        (response.Notes ??= []).Add(
                            $"source omitted: the type spans {lines} lines (limit {MaxTypeSourceLines}). members[] lists every signature; pass 'Type.Member' as symbol to read one body.");
                    }
                    else
                    {
                        response.Source = source;
                    }
                }
            }

            return response;
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<SymbolAtPositionResponse> GetSymbolAtPositionAsync(
        string? project,
        string file,
        int line,
        int? column,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("Provide a 'file' (name or path suffix) to resolve a position in.");
        }

        if (line < 1)
        {
            throw new ArgumentException($"Invalid line {line}: line numbers are 1-based.");
        }

        if (column is < 1)
        {
            throw new ArgumentException($"Invalid column {column}: column numbers are 1-based.");
        }

        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {

            var document = FindDocument(loaded.Solution, loaded.Project, file)
                ?? throw new KeyNotFoundException(FileNotFoundMessage(file, loaded.WorkspaceFailures));

            var text = await document.GetTextAsync(cancellationToken);
            if (line > text.Lines.Count)
            {
                throw new ArgumentException(
                    $"Line {line} is out of range for '{file}' — the file has {text.Lines.Count} lines.");
            }

            var textLine = text.Lines[line - 1];
            if (column.HasValue && column.Value - 1 > textLine.Span.Length)
            {
                throw new ArgumentException(
                    $"Column {column} is out of range for '{file}:{line}' — the line is {textLine.Span.Length} characters long.");
            }

            var model = await document.GetSemanticModelAsync(cancellationToken);
            var root = await document.GetSyntaxRootAsync(cancellationToken);

            ISymbol? symbol = null;
            if (model != null && root != null)
            {
                symbol = column.HasValue
                    ? await ResolveAtPositionAsync(document, model, root, textLine.Start + column.Value - 1, cancellationToken)
                    : await ResolveOnLineAsync(document, model, root, textLine, cancellationToken);
            }

            if (symbol == null)
            {
                throw new KeyNotFoundException(
                    $"No symbol found at {file}:{line}" + (column.HasValue ? $":{column}" : string.Empty) +
                    ". Use search_symbols with this file to outline its symbols.");
            }

            var (definitionFile, definitionLine) = SymbolResolver.LocationOf(symbol);

            return new SymbolAtPositionResponse
            {
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Name = symbol.Name,
                FullName = symbol.ToDisplayString(SymbolResolver.FullNameFormat),
                Kind = SymbolResolver.KindOf(symbol),
                Signature = symbol.ToDisplayString(SymbolResolver.SignatureFormat),
                // Simple (unqualified) container name, mirroring the file-outline convention — the
                // fully-qualified container is already the prefix of FullName.
                ContainingType = symbol.ContainingType?.Name,
                IsDeclaration = IsDeclaredOnLine(symbol, document, line),
                Documentation = ExtractSummary(symbol.GetDocumentationCommentXml(cancellationToken: cancellationToken)),
                DefinitionFile = SymbolResolver.Relativize(definitionFile, loaded.BaseDirectory),
                DefinitionLine = definitionLine
            };
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Resolves the symbol at an exact character <paramref name="position"/>: whatever Roslyn binds
    /// at that token first, then the enclosing declaration — so a position on the modifiers or
    /// return type of a declaration still means that declaration.
    /// </summary>
    private static async Task<ISymbol?> ResolveAtPositionAsync(
        Document document, SemanticModel model, SyntaxNode root, int position, CancellationToken cancellationToken)
    {
        var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, position, cancellationToken);
        if (symbol != null)
        {
            return symbol;
        }

        return DeclaredSymbolOfEnclosingDeclaration(model, root.FindToken(position), cancellationToken);
    }

    /// <summary>
    /// Resolves the symbol for a line-only query. Declarations on the line win (so a method's
    /// declaration line returns that method, not its return type), then the first token that binds
    /// to a referenced symbol, then the enclosing declaration as a last resort.
    /// </summary>
    private static async Task<ISymbol?> ResolveOnLineAsync(
        Document document, SemanticModel model, SyntaxNode root, TextLine line, CancellationToken cancellationToken)
    {
        var tokens = root.DescendantTokens(line.Span)
            .Where(t => t.Span.IntersectsWith(line.Span))
            .ToList();

        foreach (var token in tokens)
        {
            if (token.Parent != null && model.GetDeclaredSymbol(token.Parent, cancellationToken) is { } declared)
            {
                return declared;
            }
        }

        foreach (var token in tokens)
        {
            var symbol = await SymbolFinder.FindSymbolAtPositionAsync(document, token.SpanStart, cancellationToken);
            if (symbol != null)
            {
                return symbol;
            }
        }

        foreach (var token in tokens)
        {
            var enclosing = DeclaredSymbolOfEnclosingDeclaration(model, token, cancellationToken);
            if (enclosing != null)
            {
                return enclosing;
            }
        }

        return null;
    }

    /// <summary>
    /// Walks up from <paramref name="token"/> to the nearest ancestor node that declares a symbol
    /// (variable declarator, member, type, ...). <c>GetDeclaredSymbol</c> returns null for
    /// non-declaration nodes, so the loop simply keeps climbing until something declares.
    /// </summary>
    private static ISymbol? DeclaredSymbolOfEnclosingDeclaration(
        SemanticModel model, SyntaxToken token, CancellationToken cancellationToken)
    {
        for (var node = token.Parent; node != null; node = node.Parent)
        {
            if (model.GetDeclaredSymbol(node, cancellationToken) is { } declared)
            {
                return declared;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="symbol"/> has an in-source declaration in <paramref name="document"/>
    /// on the given 1-based <paramref name="line"/> — i.e. the requested position sits on the
    /// symbol's own declaration rather than a use site.
    /// </summary>
    private static bool IsDeclaredOnLine(ISymbol symbol, Document document, int line)
    {
        foreach (var location in symbol.Locations)
        {
            if (!location.IsInSource)
            {
                continue;
            }

            var span = location.GetLineSpan();
            if (string.Equals(span.Path, document.FilePath, StringComparison.OrdinalIgnoreCase)
                && line - 1 >= span.StartLinePosition.Line
                && line - 1 <= span.EndLinePosition.Line)
            {
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public async Task<ReferencesResponse> FindReferencesAsync(
        string? project,
        string symbol,
        bool includeDefinition,
        int max,
        CancellationToken cancellationToken = default,
        string? path = null,
        bool members = false)
    {
        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {
            var resolved = await SymbolResolver.ResolveOrThrowAsync(loaded.Solution, loaded.Project, symbol, cancellationToken);

            // members: one search per declared member of a type, each row naming its target, so
            // "who calls each method of this interface" is one call instead of one per member.
            var byMember = members && resolved is INamedTypeSymbol;
            var targets = byMember
                ? ((INamedTypeSymbol)resolved).GetMembers()
                    .Where(m => !m.IsImplicitlyDeclared && m is not INamedTypeSymbol && m is not IMethodSymbol { AssociatedSymbol: not null })
                    .ToList()
                : [resolved];

            var locations = new List<(Location Location, string? Target)>();
            foreach (var target in targets)
            {
                foreach (var reference in await SymbolFinder.FindReferencesAsync(target, loaded.Solution, cancellationToken))
                {
                    if (includeDefinition)
                    {
                        locations.AddRange(reference.Definition.Locations.Where(l => l.IsInSource).Select(l => (l, byMember ? target.Name : null)));
                    }

                    locations.AddRange(reference.Locations
                        .Where(l => !l.IsImplicit && l.Location.IsInSource)
                        .Select(l => (l.Location, byMember ? target.Name : null)));
                }
            }

            // A multi-targeted project is one Roslyn project per target framework, so the same use
            // site comes back once per project that holds the file: report it once.
            var ordered = locations
                .DistinctBy(l => (l.Location.GetLineSpan().Path, l.Location.SourceSpan, l.Target))
                .Select(l =>
                {
                    var row = ToReferenceLocation(l.Location);
                    row.Target = l.Target;
                    return row;
                })
                .OrderBy(r => r.Target, StringComparer.Ordinal)
                .ThenBy(r => r.File, StringComparer.Ordinal)
                .ThenBy(r => r.Line)
                .ToList();

            // Relativize before filtering: `path` is a prefix of the file as the caller sees it.
            RelativizePaths(ordered, loaded.BaseDirectory);
            if (!string.IsNullOrWhiteSpace(path))
            {
                var prefix = path.Replace('\\', '/').TrimStart('.', '/');
                ordered = ordered.Where(r => r.File.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            var capped = ordered.Take(Math.Max(1, max)).ToList();

            return new ReferencesResponse
            {
                Implementations = byMember ? null : await FindImplementingDeclarationsAsync(loaded, resolved, path, cancellationToken),
                TextMentions = byMember ? null : await FindTextMentionsAsync(loaded, resolved.Name, path, cancellationToken),
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Symbol = resolved.Name,
                FullName = resolved.ToDisplayString(SymbolResolver.FullNameFormat),
                TotalReferences = ordered.Count,
                Truncated = ordered.Count > capped.Count,
                References = capped,
                // Counted on the filtered rows, before the cap: with `path`, 0 means "not from there".
                // The signature carries the accessibility, which is what "unused public API" needs.
                Targets = byMember
                    ? targets.GroupBy(t => t.Name).Select(g => new ReferenceTarget
                    {
                        Name = g.Key,
                        Signature = g.First().ToDisplayString(SymbolResolver.SignatureFormat),
                        References = ordered.Count(r => r.Target == g.Key),
                        FromOtherTypes = ordered.Count(r => r.Target == g.Key && r.Member?.StartsWith(resolved.Name + ".", StringComparison.Ordinal) != true)
                    }).ToList()
                    : null
            };
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// String literals and comments naming <paramref name="name"/> as a whole word: what a
    /// reference search cannot bind (reflection, string-based use, prose). Reported with the line's
    /// text, empty included, so the caller need not grep to rule them out. First 10.
    /// </summary>
    private static async Task<List<string>> FindTextMentionsAsync(
        LoadedProject loaded, string name, string? path, CancellationToken cancellationToken, int take = 10, bool ignoreCase = false)
    {
        var prefix = string.IsNullOrWhiteSpace(path) ? null : path.Replace('\\', '/').TrimStart('.', '/');
        var word = new Regex($@"(?<!\w){Regex.Escape(name)}(?!\w)", ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        var mentions = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var document in loaded.Solution.Projects.SelectMany(p => p.Documents).DistinctBy(d => d.FilePath))
        {
            if (document.FilePath == null) continue;
            var file = SymbolResolver.Relativize(document.FilePath, loaded.BaseDirectory) ?? document.FilePath;
            if (prefix != null && !file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var text = await document.GetTextAsync(cancellationToken);
            if (!text.ToString().Contains(name, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;

            var root = await document.GetSyntaxRootAsync(cancellationToken);
            if (root == null) continue;
            var spans = root.DescendantTokens()
                .Where(t => t.RawKind is (int)CS.SyntaxKind.StringLiteralToken or (int)CS.SyntaxKind.InterpolatedStringTextToken
                    or (int)CS.SyntaxKind.SingleLineRawStringLiteralToken or (int)CS.SyntaxKind.MultiLineRawStringLiteralToken)
                .Select(t => t.Span)
                .Concat(root.DescendantTrivia()
                    .Where(t => t.RawKind is (int)CS.SyntaxKind.SingleLineCommentTrivia or (int)CS.SyntaxKind.MultiLineCommentTrivia
                        or (int)CS.SyntaxKind.SingleLineDocumentationCommentTrivia or (int)CS.SyntaxKind.MultiLineDocumentationCommentTrivia)
                    .Select(t => t.Span));
            foreach (var span in spans)
            {
                foreach (System.Text.RegularExpressions.Match match in word.Matches(text.ToString(span)))
                {
                    var line = text.Lines.GetLineFromPosition(span.Start + match.Index);
                    mentions.Add($"{file}:{line.LineNumber + 1}: {line.ToString().Trim()}");
                }
            }
        }

        return mentions.Take(take).ToList();
    }

    /// <summary>
    /// The declarations that implement or override <paramref name="symbol"/> — not use sites, so
    /// absent from the rows, yet a rename or signature change edits them too. <c>null</c> for a
    /// symbol that cannot be implemented or overridden; an empty list says there are none.
    /// </summary>
    private static async Task<List<string>?> FindImplementingDeclarationsAsync(
        LoadedProject loaded, ISymbol symbol, string? path, CancellationToken cancellationToken)
    {
        if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol)
            || !(symbol.ContainingType?.TypeKind == TypeKind.Interface || symbol.IsVirtual || symbol.IsAbstract || symbol.IsOverride))
        {
            return null;
        }

        var prefix = string.IsNullOrWhiteSpace(path) ? null : path.Replace('\\', '/').TrimStart('.', '/');
        var found = (await SymbolFinder.FindImplementationsAsync(symbol, loaded.Solution, projects: null, cancellationToken))
            .Concat(await SymbolFinder.FindOverridesAsync(symbol, loaded.Solution, projects: null, cancellationToken));
        return found
            .Select(s => (Symbol: s, Location: SymbolResolver.LocationOf(s)))
            .Where(x => x.Location.File != null)
            .Select(x => (x.Symbol, File: SymbolResolver.Relativize(x.Location.File, loaded.BaseDirectory)!, x.Location.Line))
            .Where(x => prefix == null || x.File.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(x => $"{x.Symbol.ContainingType?.Name}.{x.Symbol.Name} {x.File}:{x.Line}")
            .Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList();
    }

    private static ReferenceLocation ToReferenceLocation(Location location)
    {
        var span = location.GetLineSpan();
        var snippet = string.Empty;
        var sourceText = location.SourceTree?.GetText();
        if (sourceText != null)
        {
            var lineIndex = span.StartLinePosition.Line;
            if (lineIndex >= 0 && lineIndex < sourceText.Lines.Count)
            {
                snippet = sourceText.Lines[lineIndex].ToString().Trim();
            }
        }

        return new ReferenceLocation
        {
            File = span.Path,
            Line = span.StartLinePosition.Line + 1,
            Member = EnclosingMemberOf(location),
            Snippet = snippet
        };
    }

    /// <summary>
    /// <c>Type.Member</c> of the declaration a location sits in — what "who uses this" actually asks
    /// for. Syntax only (no semantic model): the nearest member declaration and its nearest type.
    /// Null at type or namespace level (a base list, an attribute on a type, a using directive).
    /// </summary>
    private static string? EnclosingMemberOf(Location location)
    {
        var node = location.SourceTree?.GetRoot().FindNode(location.SourceSpan);
        var member = node?.AncestorsAndSelf().FirstOrDefault(n =>
            n is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or BaseFieldDeclarationSyntax);
        var name = member switch
        {
            MethodDeclarationSyntax m => m.Identifier.ValueText,
            ConstructorDeclarationSyntax => ".ctor",
            PropertyDeclarationSyntax p => p.Identifier.ValueText,
            EventDeclarationSyntax e => e.Identifier.ValueText,
            BaseFieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.ValueText,
            IndexerDeclarationSyntax => "this[]",
            OperatorDeclarationSyntax o => "operator " + o.OperatorToken.ValueText,
            _ => null // conversion operators, destructors, type-level sites: no useful short name
        };
        if (name is null) return null;

        var type = member!.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText;
        return type is null ? name : $"{type}.{name}";
    }

    /// <inheritdoc/>
    public async Task<ImplementationsResponse> FindImplementationsAsync(
        string? project,
        string symbol,
        int max,
        CancellationToken cancellationToken = default)
    {
        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {
            var resolved = await SymbolResolver.ResolveOrThrowAsync(loaded.Solution, loaded.Project, symbol, cancellationToken);
            var solution = loaded.Solution;

            var results = new List<ISymbol>();

            if (resolved is INamedTypeSymbol type)
            {
                if (type.TypeKind == TypeKind.Interface)
                {
                    results.AddRange(await SymbolFinder.FindImplementationsAsync(type, solution, transitive: true, projects: null, cancellationToken));
                    results.AddRange(await SymbolFinder.FindDerivedInterfacesAsync(type, solution, transitive: true, projects: null, cancellationToken));
                }
                else
                {
                    results.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, solution, transitive: true, projects: null, cancellationToken));
                }
            }
            else if (resolved is IMethodSymbol or IPropertySymbol or IEventSymbol)
            {
                results.AddRange(await SymbolFinder.FindImplementationsAsync(resolved, solution, projects: null, cancellationToken));
                results.AddRange(await SymbolFinder.FindOverridesAsync(resolved, solution, projects: null, cancellationToken));
            }
            else
            {
                throw new ArgumentException(
                    $"find_implementations expects an interface, class, or member symbol, but '{symbol}' is a {SymbolResolver.KindOf(resolved)}.");
            }

            // In-source only: for a framework interface (IDisposable) SymbolFinder also returns every
            // implementer in every referenced assembly - 756 rows here, 8 of them the caller's.
            var ordered = results
                .Where(s => s.Locations.Any(l => l.IsInSource))
                .Distinct(SymbolEqualityComparer.Default)
                .Cast<ISymbol>()
                .OrderBy(s => s.ToDisplayString(SymbolResolver.FullNameFormat), StringComparer.Ordinal)
                .ToList();

            var capped = ordered.Take(Math.Max(1, max)).Select(SymbolResolver.ToSummary).ToList();
            RelativizePaths(capped, loaded.BaseDirectory);

            return new ImplementationsResponse
            {
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Symbol = resolved.Name,
                FullName = resolved.ToDisplayString(SymbolResolver.FullNameFormat),
                Kind = SymbolResolver.KindOf(resolved),
                TotalFound = ordered.Count,
                Truncated = ordered.Count > capped.Count,
                Implementations = capped
            };
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<CallGraphResponse> GetCallGraphAsync(
        string? project,
        string method,
        string direction,
        int depth,
        int max,
        CancellationToken cancellationToken = default)
    {
        var normalizedDirection = NormalizeDirection(direction, "callers", "callees", "both", defaultValue: "callers");
        var boundedDepth = Math.Clamp(depth <= 0 ? 1 : depth, 1, MaxCallGraphDepth);

        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {
            var resolved = await SymbolResolver.ResolveOrThrowAsync(loaded.Solution, loaded.Project, method, cancellationToken);

            if (resolved is not IMethodSymbol methodSymbol)
            {
                throw new ArgumentException(
                    $"get_call_graph expects a method, but '{method}' is a {SymbolResolver.KindOf(resolved)}.");
            }

            var response = new CallGraphResponse
            {
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Method = methodSymbol.Name,
                // Parameter-qualified (with simple parameter-type names) to match the node keys used for
                // cycle detection below.
                FullName = SymbolResolver.CallNodeName(methodSymbol),
                Direction = normalizedDirection,
                Depth = boundedDepth
            };

            var budget = new Counter { Remaining = Math.Max(1, max) };

            if (normalizedDirection is "callers" or "both")
            {
                response.Callers = await BuildCallersAsync(methodSymbol, loaded.Solution, boundedDepth,
                    new HashSet<string> { response.FullName }, budget, cancellationToken);
            }

            if (normalizedDirection is "callees" or "both")
            {
                budget.Remaining = Math.Max(1, max);
                response.Callees = await BuildCalleesAsync(methodSymbol, loaded.Solution, boundedDepth,
                    new HashSet<string> { response.FullName }, budget, cancellationToken);
            }

            // Always stated, true or false: an absent flag reads as "unknown", and an agent that
            // cannot tell whether the list is whole re-reads the method to check.
            response.Truncated = budget.Cut;

            var baseDir = loaded.BaseDirectory;
            RelativizePaths(response.Callers, baseDir);
            RelativizePaths(response.Callees, baseDir);

            return response;
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    private async Task<List<CallGraphNode>> BuildCallersAsync(
        IMethodSymbol method, Solution solution, int depth, HashSet<string> path, Counter budget, CancellationToken cancellationToken)
    {
        var nodes = new List<CallGraphNode>();
        var callers = await SymbolFinder.FindCallersAsync(method, solution, cancellationToken);

        // Same caller, seen once per target framework of a multi-targeted project: keep one.
        var seen = new HashSet<(string, string?, int?)>();

        foreach (var caller in callers)
        {
            if (budget.Remaining <= 0) { budget.Cut = true; break; }

            var callingSymbol = caller.CallingSymbol;
            var node = ToNode(callingSymbol);
            var key = node.FullName;
            if (!seen.Add((key, node.File, node.Line))) continue;
            budget.Remaining--;

            if (path.Contains(key))
            {
                node.Truncated = true;
            }
            else if (depth - 1 > 0 && callingSymbol is IMethodSymbol callingMethod)
            {
                path.Add(key);
                node.Children = await BuildCallersAsync(callingMethod, solution, depth - 1, path, budget, cancellationToken);
                path.Remove(key);
            }
            // At the depth limit the node is simply not expanded: `children` is absent. `truncated`
            // is kept for a cycle, where an edge really was cut.

            nodes.Add(node);
        }

        return nodes;
    }

    private async Task<List<CallGraphNode>> BuildCalleesAsync(
        IMethodSymbol method, Solution solution, int depth, HashSet<string> path, Counter budget, CancellationToken cancellationToken)
    {
        var nodes = new List<CallGraphNode>();
        var callees = await GetCalleesAsync(method, solution, cancellationToken);

        foreach (var callee in callees)
        {
            if (budget.Remaining <= 0) { budget.Cut = true; break; }
            budget.Remaining--;

            var node = ToNode(callee);
            var key = node.FullName;

            if (path.Contains(key))
            {
                node.Truncated = true;
            }
            else if (depth - 1 > 0)
            {
                path.Add(key);
                node.Children = await BuildCalleesAsync(callee, solution, depth - 1, path, budget, cancellationToken);
                path.Remove(key);
            }
            // At the depth limit the node is simply not expanded: `children` is absent. `truncated`
            // is kept for a cycle, where an edge really was cut.

            nodes.Add(node);
        }

        return nodes;
    }

    private static async Task<List<IMethodSymbol>> GetCalleesAsync(IMethodSymbol method, Solution solution, CancellationToken cancellationToken)
    {
        var result = new List<IMethodSymbol>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        foreach (var syntaxRef in method.DeclaringSyntaxReferences)
        {
            var node = await syntaxRef.GetSyntaxAsync(cancellationToken);
            var document = solution.GetDocument(node.SyntaxTree);
            if (document == null) continue;

            var model = await document.GetSemanticModelAsync(cancellationToken);
            if (model == null) continue;

            foreach (var invocation in node.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation, cancellationToken).Symbol is IMethodSymbol called
                    && seen.Add(called.OriginalDefinition))
                {
                    result.Add(called.OriginalDefinition);
                }
            }

            foreach (var creation in node.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(creation, cancellationToken).Symbol is IMethodSymbol ctor
                    && seen.Add(ctor.OriginalDefinition))
                {
                    result.Add(ctor.OriginalDefinition);
                }
            }
        }

        return result;
    }

    private static CallGraphNode ToNode(ISymbol symbol)
    {
        var (file, line) = SymbolResolver.LocationOf(symbol);
        return new CallGraphNode
        {
            // Parameter-qualified so overloads get distinct node keys — otherwise cycle detection
            // would treat a call to a different overload of an ancestor as a false cycle. It also
            // stands in for the signature, which is omitted from call-graph nodes to save tokens.
            FullName = SymbolResolver.CallNodeName(symbol),
            File = file,
            Line = line
        };
    }

    /// <inheritdoc/>
    public async Task<TypeHierarchyResponse> GetTypeHierarchyAsync(
        string? project,
        string type,
        string direction,
        int max,
        CancellationToken cancellationToken = default)
    {
        var normalizedDirection = NormalizeDirection(direction, "base", "derived", "both", defaultValue: "both");

        using var loaded = await _projectLoader.LoadAsync(project, cancellationToken);
        try
        {
            var resolved = await SymbolResolver.ResolveOrThrowAsync(loaded.Solution, loaded.Project, type, cancellationToken);

            if (resolved is not INamedTypeSymbol namedType)
            {
                throw new ArgumentException(
                    $"get_type_hierarchy expects a type, but '{type}' is a {SymbolResolver.KindOf(resolved)}.");
            }

            var response = new TypeHierarchyResponse
            {
                ResolvedPath = loaded.ResolvedPath,
                Notes = await RestoreState.DescribeAsync(loaded.Solution, cancellationToken),
                Type = namedType.Name,
                FullName = namedType.ToDisplayString(SymbolResolver.FullNameFormat),
                Direction = normalizedDirection
            };

            if (normalizedDirection is "base" or "both")
            {
                var baseTypes = new List<SymbolSummary>();
                for (var baseType = namedType.BaseType; baseType != null && baseType.SpecialType != SpecialType.System_Object; baseType = baseType.BaseType)
                {
                    baseTypes.Add(SymbolResolver.ToSummary(baseType));
                }

                response.BaseTypes = baseTypes;
                response.Interfaces = namedType.AllInterfaces
                    .Select(SymbolResolver.ToSummary)
                    .ToList();
            }

            if (normalizedDirection is "derived" or "both")
            {
                var derived = new List<ISymbol>();
                if (namedType.TypeKind == TypeKind.Interface)
                {
                    derived.AddRange(await SymbolFinder.FindImplementationsAsync(namedType, loaded.Solution, transitive: true, projects: null, cancellationToken));
                    derived.AddRange(await SymbolFinder.FindDerivedInterfacesAsync(namedType, loaded.Solution, transitive: true, projects: null, cancellationToken));
                }
                else
                {
                    derived.AddRange(await SymbolFinder.FindDerivedClassesAsync(namedType, loaded.Solution, transitive: true, projects: null, cancellationToken));
                }

                var orderedDerived = derived
                    .Distinct(SymbolEqualityComparer.Default)
                    .Cast<ISymbol>()
                    .OrderBy(s => s.ToDisplayString(SymbolResolver.FullNameFormat), StringComparer.Ordinal)
                    .ToList();

                var cappedDerived = orderedDerived.Take(Math.Max(1, max)).Select(SymbolResolver.ToSummary).ToList();
                response.DerivedTypes = cappedDerived;
                response.DerivedTypesTruncated = orderedDerived.Count > cappedDerived.Count;
            }

            var baseDir = loaded.BaseDirectory;
            RelativizePaths(response.BaseTypes, baseDir);
            RelativizePaths(response.Interfaces, baseDir);
            RelativizePaths(response.DerivedTypes, baseDir);

            return response;
        }
        catch (Exception ex)
        {
            // Name the checkout that answered, so the failure envelope can tell
            // "the symbol is not here" apart from "you asked the wrong checkout".
            ResolvedPathStamp.Stamp(ex, loaded);
            await RestoreState.StampAsync(ex, loaded.Solution, cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// Lean per-symbol projection for a single-file outline: name, kind, signature (which already
    /// carries accessibility, modifiers, and return type), line, and containing type. The file path
    /// and fully-qualified name are intentionally omitted — the file is on the response and the FQN
    /// is <c>containingType + name</c> — so the outline does not repeat them on every symbol.
    /// </summary>
    private static SymbolSummary LeanOutlineSummary(ISymbol symbol)
    {
        var (_, line) = SymbolResolver.LocationOf(symbol);
        return new SymbolSummary
        {
            Name = symbol.Name,
            Kind = SymbolResolver.KindOf(symbol),
            Signature = symbol.ToDisplayString(SymbolResolver.SignatureFormat),
            Line = line,
            // Simple (unqualified) container name: within a single file's outline it disambiguates
            // members without repeating the full namespace on every row (the file already scopes it).
            ContainingType = symbol.ContainingType?.Name
        };
    }

    /// <summary>
    /// Locates <paramref name="file"/> across every C# project in <paramref name="solution"/>,
    /// preferring path-suffix matches over bare-filename matches, and the <paramref name="anchor"/>'s
    /// documents over sibling projects', so an outline works for files the anchor doesn't own.
    /// </summary>
    private static Document? FindDocument(Solution solution, Project anchor, string file)
    {
        var normalized = file.Replace('\\', '/');
        var projects = SymbolResolver.OrderedCSharpProjects(solution, anchor);

        return projects.SelectMany(p => p.Documents).FirstOrDefault(d => IsPathSuffixMatch(d.FilePath, normalized))
               ?? projects.SelectMany(p => p.Documents).FirstOrDefault(d =>
                   d.Name.Equals(Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Matches <paramref name="normalizedQuery"/> against a document path only on directory-segment
    /// boundaries, so "Service.cs" matches ".../Service.cs" but not ".../UserService.cs".
    /// </summary>
    private static bool IsPathSuffixMatch(string? filePath, string normalizedQuery)
    {
        if (filePath == null)
        {
            return false;
        }

        var normalizedPath = filePath.Replace('\\', '/');
        return normalizedPath.Equals(normalizedQuery, StringComparison.OrdinalIgnoreCase)
            || normalizedPath.EndsWith("/" + normalizedQuery, StringComparison.OrdinalIgnoreCase);
    }

    private static Func<string, bool> BuildNameMatcher(string query)
    {
        if (query.Contains('*') || query.Contains('?'))
        {
            var pattern = "^" + Regex.Escape(query).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            var regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return name => regex.IsMatch(name);
        }

        return name => name.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> NormalizeKinds(string[]? kinds) =>
        kinds == null
            ? new HashSet<string>()
            : kinds.Where(k => !string.IsNullOrWhiteSpace(k))
                   .Select(k => k.Trim().ToLowerInvariant())
                   .ToHashSet();

    private static bool MatchesKinds(ISymbol symbol, HashSet<string> kinds)
    {
        if (kinds.Count == 0) return true;

        var kind = SymbolResolver.KindOf(symbol);
        if (kinds.Contains(kind)) return true;
        if (kinds.Contains("type") && symbol is INamedTypeSymbol) return true;
        if (kinds.Contains("member") && symbol is IMethodSymbol or IPropertySymbol or IFieldSymbol or IEventSymbol) return true;

        return false;
    }

    private static string NormalizeDirection(string? direction, string a, string b, string both, string defaultValue)
    {
        if (string.IsNullOrWhiteSpace(direction)) return defaultValue;

        var normalized = direction.Trim().ToLowerInvariant();
        if (normalized == a || normalized == b || normalized == both) return normalized;

        throw new ArgumentException($"Invalid direction '{direction}'. Valid values: {a}, {b}, {both}.");
    }

    private static string? ExtractSummary(string? documentationXml)
    {
        if (string.IsNullOrWhiteSpace(documentationXml)) return null;

        try
        {
            var doc = XDocument.Parse(documentationXml);
            var summary = doc.Descendants("summary").FirstOrDefault();
            if (summary == null) return null;

            var text = string.Concat(summary.Nodes().Select(n => n is XElement element ? element.Value : n.ToString()));
            var collapsed = Regex.Replace(text, @"\s+", " ").Trim();
            return collapsed.Length == 0 ? null : collapsed;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>Mutable traversal budget shared across recursive call-graph expansion.</summary>
    private sealed class Counter
    {
        public int Remaining { get; set; }

        /// <summary>Set when <c>max</c> stopped the walk with nodes left to visit.</summary>
        public bool Cut { get; set; }
    }
}
