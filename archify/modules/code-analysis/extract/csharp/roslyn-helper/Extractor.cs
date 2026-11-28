using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Archify.RoslynHelper;

// Builds one in-memory compilation per captured project (mirroring how the
// projects really compile: internals visible inside one project, cross-project
// use only through declared references), plus one compilation for loose files.
// Nothing is restored, built or executed: references are the host runtime's
// own assemblies, so third-party types simply never bind and stay visible as
// unbound evidence instead of being guessed.
public sealed class Extractor
{
    private readonly Dictionary<string, SyntaxTree> treeByPath = new();
    private readonly Dictionary<SyntaxTree, string> pathByTree = new();
    private readonly Dictionary<string, SourceText> textByPath = new();
    private readonly HashSet<string> declaredNamespaces = new(StringComparer.Ordinal);
    private readonly HashSet<string> declaredTypeNames = new(StringComparer.Ordinal);

    public HelperOutput Run(HelperInput input)
    {
        ParseSources(input);
        CollectDeclaredNames();
        var compilations = BuildCompilations(input, HostReferences());
        return AnalyzeUnits(BuildUnits(input, compilations));
    }

    private void ParseSources(HelperInput input)
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        foreach (var pair in input.Sources.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var text = SourceText.From(Encoding.UTF8.GetString(Convert.FromBase64String(pair.Value)));
            textByPath[pair.Key] = text;
            var tree = CSharpSyntaxTree.ParseText(text, parseOptions, pair.Key);
            treeByPath[pair.Key] = tree;
            pathByTree[tree] = pair.Key;
        }
    }

    private void CollectDeclaredNames()
    {
        foreach (var tree in treeByPath.Values)
            CollectDeclaredNames(tree);
    }

    private HelperOutput AnalyzeUnits(List<AnalysisUnit> units)
    {
        var output = new HelperOutput { Tool = CreateToolInfo() };
        foreach (var unit in units.OrderBy(u => u.Path, StringComparer.Ordinal))
            output.Files.Add(AnalyzeFile(unit));
        return output;
    }

    private static ToolInfo CreateToolInfo()
    {
        return new ToolInfo
        {
            Roslyn = typeof(CSharpCompilation).Assembly.GetName().Version?.ToString() ?? "unknown",
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
        };
    }

    private List<AnalysisUnit> BuildUnits(HelperInput input, Dictionary<string, CSharpCompilation> compilations)
    {
        var units = new List<AnalysisUnit>();
        var projectFiles = input.Projects.SelectMany(project => project.Files.Select(file => new { project.Id, file }));
        foreach (var pair in projectFiles)
        {
            var unit = ProjectUnit(pair.Id, pair.file, compilations);
            if (unit != null) units.Add(unit);
        }
        AddLooseUnits(input, compilations, units);
        return units;
    }

    private AnalysisUnit? ProjectUnit(string projectId, string file, Dictionary<string, CSharpCompilation> compilations)
    {
        if (!treeByPath.TryGetValue(file, out var tree)) return null;
        if (!compilations.TryGetValue(projectId, out var compilation)) return null;
        return new AnalysisUnit { Path = file, Tree = tree, Compilation = compilation };
    }

    private void AddLooseUnits(HelperInput input, Dictionary<string, CSharpCompilation> compilations, List<AnalysisUnit> units)
    {
        if (!compilations.TryGetValue("", out var compilation)) return;
        foreach (var tree in input.LooseFiles.Where(file => treeByPath.ContainsKey(file)).Select(file => treeByPath[file]))
            units.Add(new AnalysisUnit { Path = pathByTree[tree], Tree = tree, Compilation = compilation });
    }

    private void CollectDeclaredNames(SyntaxTree tree)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
            CollectDeclaredName(node);
    }

    private void CollectDeclaredName(SyntaxNode node)
    {
        switch (node)
        {
            case NamespaceDeclarationSyntax ns:
                AddNamespaceParts(ns.Name.ToString());
                break;
            case FileScopedNamespaceDeclarationSyntax fns:
                AddNamespaceParts(fns.Name.ToString());
                break;
            case TypeDeclarationSyntax type:
                declaredTypeNames.Add(type.Identifier.ValueText);
                break;
            case EnumDeclarationSyntax en:
                declaredTypeNames.Add(en.Identifier.ValueText);
                break;
            case DelegateDeclarationSyntax del:
                declaredTypeNames.Add(del.Identifier.ValueText);
                break;
        }
    }

    private void AddNamespaceParts(string dotted)
    {
        var parts = dotted.Split('.');
        for (var i = 1; i <= parts.Length; i += 1)
            declaredNamespaces.Add(string.Join(".", parts.Take(i)));
    }

    private static List<MetadataReference> HostReferences()
    {
        var result = new List<MetadataReference>();
        var data = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (data == null) return result;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in data.Split(Path.PathSeparator))
            AddHostReference(candidate, seen, result);
        return result;
    }

    private static void AddHostReference(string candidate, HashSet<string> seen, List<MetadataReference> result)
    {
        if (!candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return;
        if (!seen.Add(Path.GetFileNameWithoutExtension(candidate))) return;
        try { result.Add(MetadataReference.CreateFromFile(candidate)); }
        catch { /* non-managed or unreadable host assembly: skip */ }
    }

    private Dictionary<string, CSharpCompilation> BuildCompilations(HelperInput input, List<MetadataReference> host)
    {
        var byId = input.Projects.ToDictionary(project => project.Id, StringComparer.Ordinal);
        var created = CreateProjectCompilations(input.Projects, host);
        AddProjectReferences(input.Projects, byId, created);
        var compilations = new Dictionary<string, CSharpCompilation>(created, StringComparer.Ordinal);
        AddLooseCompilation(input, host, created, compilations);
        return compilations;
    }

    private Dictionary<string, CSharpCompilation> CreateProjectCompilations(List<ProjectInput> projects, List<MetadataReference> host)
    {
        var created = new Dictionary<string, CSharpCompilation>(StringComparer.Ordinal);
        foreach (var project in projects)
            created[project.Id] = CreateProjectCompilation(project, host);
        return created;
    }

    private CSharpCompilation CreateProjectCompilation(ProjectInput project, List<MetadataReference> host)
    {
        var trees = project.Files.Where(file => treeByPath.ContainsKey(file)).Select(file => treeByPath[file]).ToList();
        return CSharpCompilation.Create(
            project.Name, trees, host,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private void AddProjectReferences(
        List<ProjectInput> projects,
        Dictionary<string, ProjectInput> byId,
        Dictionary<string, CSharpCompilation> created)
    {
        var closureCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var project in TopoOrder(projects, byId))
        {
            var references = ProjectReferences(project, byId, created, closureCache);
            if (references.Count > 0)
                created[project.Id] = created[project.Id].AddReferences(references);
        }
    }

    private List<MetadataReference> ProjectReferences(
        ProjectInput project,
        Dictionary<string, ProjectInput> byId,
        Dictionary<string, CSharpCompilation> created,
        Dictionary<string, List<string>> closureCache)
    {
        return ReferenceClosure(project.Id, byId, closureCache)
            .Where(refId => refId != project.Id && created.ContainsKey(refId))
            .Select(refId => (MetadataReference)created[refId].ToMetadataReference())
            .ToList();
    }

    private static List<string> ReferenceClosure(
        string id,
        Dictionary<string, ProjectInput> byId,
        Dictionary<string, List<string>> closureCache)
    {
        if (closureCache.TryGetValue(id, out var memo)) return memo;
        var result = TraverseReferences(id, byId);
        closureCache[id] = result;
        return result;
    }

    private static List<string> TraverseReferences(string id, Dictionary<string, ProjectInput> byId)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        var queue = new Queue<string>();
        EnqueueReferences(id, byId, queue);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!seen.Add(current) || !byId.ContainsKey(current)) continue;
            result.Add(current);
            EnqueueReferences(current, byId, queue);
        }
        return result;
    }

    private static void EnqueueReferences(string id, Dictionary<string, ProjectInput> byId, Queue<string> queue)
    {
        if (!byId.TryGetValue(id, out var project)) return;
        foreach (var reference in project.References) queue.Enqueue(reference);
    }

    private void AddLooseCompilation(
        HelperInput input,
        List<MetadataReference> host,
        Dictionary<string, CSharpCompilation> created,
        Dictionary<string, CSharpCompilation> compilations)
    {
        var looseTrees = input.LooseFiles.Where(file => treeByPath.ContainsKey(file)).Select(file => treeByPath[file]).ToList();
        if (looseTrees.Count == 0) return;
        var projectReferences = created.Values.Select(c => c.ToMetadataReference()).Cast<MetadataReference>().ToList();
        compilations[""] = CSharpCompilation.Create(
            "archify-loose-files", looseTrees, host.Concat(projectReferences),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static List<ProjectInput> TopoOrder(List<ProjectInput> projects, Dictionary<string, ProjectInput> byId)
    {
        // Dependency order first so acyclic references are populated before their
        // consumers. Declared reference cycles cannot compile in reality; keeping
        // their in-memory references is a lenient best-effort reading of the source.
        var ordered = new List<ProjectInput>();
        var orderedIds = new HashSet<string>(StringComparer.Ordinal);
        var remaining = new List<ProjectInput>(projects);
        var guard = projects.Count * (projects.Count + 2);
        while (remaining.Count > 0 && guard > 0)
        {
            guard -= 1;
            var ready = remaining.Where(project => project.References.All(reference => AlreadyOrdered(reference, byId, orderedIds))).ToList();
            if (ready.Count == 0) ready.Add(remaining[0]);
            foreach (var project in ready)
            {
                ordered.Add(project);
                orderedIds.Add(project.Id);
                remaining.Remove(project);
            }
        }
        return ordered;
    }

    private static bool AlreadyOrdered(string reference, Dictionary<string, ProjectInput> byId, HashSet<string> orderedIds)
        => !byId.ContainsKey(reference) || orderedIds.Contains(reference);

    private FileOutput AnalyzeFile(AnalysisUnit unit)
    {
        var result = new FileOutput { Path = unit.Path };
        var syntaxError = FirstSyntaxError(unit.Tree);
        if (syntaxError != null)
        {
            result.SyntaxError = syntaxError;
            return result; // parse-error files keep their file record but contribute no imports
        }

        var model = unit.Compilation.GetSemanticModel(unit.Tree);
        RecordReferences(result, model, unit.Tree.GetRoot());
        result.Functions = FunctionMeasurement.Measure(unit.Tree.GetRoot(), textByPath[unit.Path]);
        return result;
    }

    private static string? FirstSyntaxError(SyntaxTree tree)
    {
        return tree.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .OrderBy(d => d.Location.SourceSpan.Start)
            .Select(d => d.GetMessage())
            .FirstOrDefault();
    }

    private void RecordReferences(FileOutput result, SemanticModel model, SyntaxNode root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in root.DescendantNodes().Where(IsReferenceCandidate))
            RecordReference(result, seen, model, node);
    }

    private void RecordReference(FileOutput result, HashSet<string> seen, SemanticModel model, SyntaxNode node)
    {
        var binding = BindingFor(model, node);
        if (!binding.Available) return;
        if (binding.Symbol != null)
        {
            RecordSymbolReference(result, seen, node, binding.Symbol);
            return;
        }
        if (binding.Candidates.Length > 0)
        {
            RecordCandidateReference(result, seen, node, binding.Candidates);
            return;
        }
        RecordUnbound(result, seen, node);
    }

    private static ReferenceBinding BindingFor(SemanticModel model, SyntaxNode node)
    {
        try
        {
            var info = model.GetSymbolInfo(node);
            var candidates = info.CandidateReason != CandidateReason.None ? info.CandidateSymbols : ImmutableArray<ISymbol>.Empty;
            return new ReferenceBinding { Available = true, Symbol = info.Symbol, Candidates = candidates };
        }
        catch
        {
            return new ReferenceBinding { Available = false, Candidates = ImmutableArray<ISymbol>.Empty };
        }
    }

    private void RecordSymbolReference(FileOutput result, HashSet<string> seen, SyntaxNode node, ISymbol symbol)
    {
        var type = UnwrapType(symbol);
        if (type != null) RecordTypeReference(result, seen, node, type);
    }

    private void RecordCandidateReference(FileOutput result, HashSet<string> seen, SyntaxNode node, ImmutableArray<ISymbol> candidates)
    {
        var types = candidates.Select(UnwrapType).Where(type => type != null).Cast<INamedTypeSymbol>().ToList();
        if (types.Count == 0) return;
        var sourceTypes = types.SelectMany(type => SourceFiles(type)).Distinct(StringComparer.Ordinal).ToList();
        if (sourceTypes.Count == 1)
            RecordTypeReference(result, seen, node, types[0]);
        if (sourceTypes.Count > 1)
            RecordUnresolved(result, seen, node, "ambiguous");
    }

    private void RecordTypeReference(FileOutput result, HashSet<string> seen, SyntaxNode node, INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        var targets = SourceFiles(definition).Where(file => file != result.Path).Distinct(StringComparer.Ordinal).ToList();
        foreach (var target in targets)
        {
            var span = node.GetLocation().GetLineSpan();
            var key = "source|" + target + "|" + definition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            if (!seen.Add(key)) continue;
            result.References.Add(new ReferenceOutput
            {
                Line = span.StartLinePosition.Line + 1,
                Column = span.StartLinePosition.Character + 1,
                Specifier = definition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat),
                Status = "source",
                Target = target,
            });
        }
    }

    private IEnumerable<string> SourceFiles(INamedTypeSymbol type)
    {
        foreach (var location in type.Locations.Where(l => l.IsInSource))
            if (location.SourceTree != null && pathByTree.TryGetValue(location.SourceTree, out var file))
                yield return file;
    }

    private void RecordUnresolved(FileOutput result, HashSet<string> seen, SyntaxNode node, string status)
    {
        var span = node.GetLocation().GetLineSpan();
        var written = WrittenForm(node);
        var key = status + "|" + written;
        if (!seen.Add(key)) return;
        result.References.Add(new ReferenceOutput
        {
            Line = span.StartLinePosition.Line + 1,
            Column = span.StartLinePosition.Character + 1,
            Specifier = written,
            Status = status,
        });
    }

    private void RecordUnbound(FileOutput result, HashSet<string> seen, SyntaxNode node)
    {
        // Names that bind to nothing at all: missing third-party types, or
        // internal types in excluded/out-of-scope files. Classify by namespace
        // prefix against everything declared in captured source; documented as
        // a heuristic, never an edge.
        var written = WrittenForm(node);
        if (written.Length == 0) return;
        var status = LooksInternal(written) ? "unbound-internal" : "unbound-external";
        if (!seen.Add(status + "|" + written)) return;
        var span = node.GetLocation().GetLineSpan();
        result.References.Add(new ReferenceOutput
        {
            Line = span.StartLinePosition.Line + 1,
            Column = span.StartLinePosition.Character + 1,
            Specifier = written,
            Status = status,
        });
    }

    private bool LooksInternal(string written)
    {
        var firstSegment = written.Split('.')[0];
        if (declaredTypeNames.Contains(firstSegment) || declaredNamespaces.Contains(written)) return true;
        return declaredNamespaces.Any(ns => NamespaceMatches(ns, written, firstSegment));
    }

    private static bool NamespaceMatches(string declared, string written, string firstSegment)
    {
        return declared.StartsWith(firstSegment + ".", StringComparison.Ordinal)
            || written.StartsWith(declared + ".", StringComparison.Ordinal);
    }

    private static bool IsReferenceCandidate(SyntaxNode node)
    {
        if (node is not (IdentifierNameSyntax or GenericNameSyntax)) return false;
        // "var" is a contextual keyword, never a written type dependency; a
        // user type cannot bear the name. When inference fails it would
        // otherwise surface as unbound noise.
        if (node is IdentifierNameSyntax identifier && identifier.Identifier.ValueText == "var") return false;
        // Using directives never produce evidence, even using-static or alias
        // forms: actual uses of the imported names bind at their own sites.
        return !node.Ancestors().OfType<UsingDirectiveSyntax>().Any();
    }

    private static string WrittenForm(SyntaxNode node)
    {
        // Expand through qualified names and member access to the outermost
        // dotted chain, so every identifier in one written chain classifies and
        // deduplicates as the same logical reference.
        SyntaxNode current = node;
        while (current.Parent is QualifiedNameSyntax) current = current.Parent;
        while (true)
        {
            if (current.Parent is not MemberAccessExpressionSyntax access) break;
            if (!IsMemberAccessPart(access, current)) break;
            current = access;
        }
        var text = current.ToString();
        return text.Length > 120 ? text.Substring(0, 120) : text;
    }

    private static bool IsMemberAccessPart(MemberAccessExpressionSyntax access, SyntaxNode node)
    {
        if (access.Expression == node) return true;
        return access.Name == node;
    }

    private static INamedTypeSymbol? UnwrapType(ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol type) return type;
        if (symbol is IAliasSymbol alias) return alias.Target as INamedTypeSymbol;
        return MemberOwner(symbol);
    }

    private static INamedTypeSymbol? MemberOwner(ISymbol symbol)
    {
        if (symbol is IMethodSymbol method) return method.ContainingType;
        if (symbol is IPropertySymbol property) return property.ContainingType;
        if (symbol is IFieldSymbol field) return field.ContainingType;
        if (symbol is IEventSymbol evt) return evt.ContainingType;
        return null;
    }

    private sealed class AnalysisUnit
    {
        public required string Path { get; init; }
        public required SyntaxTree Tree { get; init; }
        public required CSharpCompilation Compilation { get; init; }
    }

    private sealed class ReferenceBinding
    {
        public bool Available { get; init; }
        public ISymbol? Symbol { get; init; }
        public ImmutableArray<ISymbol> Candidates { get; init; }
    }
}
