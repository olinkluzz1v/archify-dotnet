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
    private readonly List<(string path, SyntaxTree tree, CSharpCompilation compilation)> units = new();
    private readonly HashSet<string> declaredNamespaces = new(StringComparer.Ordinal);
    private readonly HashSet<string> declaredTypeNames = new(StringComparer.Ordinal);

    public HelperOutput Run(HelperInput input)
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

        foreach (var tree in treeByPath.Values)
            CollectDeclaredNames(tree);

        var references = HostReferences();
        var compilations = BuildCompilations(input, references);

        foreach (var project in input.Projects)
            foreach (var file in project.Files)
                if (treeByPath.TryGetValue(file, out var tree) && compilations.TryGetValue(project.Id, out var comp))
                    units.Add((file, tree, comp));
        var loose = input.LooseFiles.Where(f => treeByPath.ContainsKey(f)).Select(f => treeByPath[f]).ToList();
        if (loose.Count > 0 && compilations.TryGetValue("", out var looseComp))
            foreach (var tree in loose)
                units.Add((pathByTree[tree], tree, looseComp));

        var output = new HelperOutput
        {
            Tool = new ToolInfo
            {
                Roslyn = typeof(CSharpCompilation).Assembly.GetName().Version?.ToString() ?? "unknown",
                Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            },
        };
        foreach (var (path, tree, compilation) in units.OrderBy(u => u.path, StringComparer.Ordinal))
            output.Files.Add(AnalyzeFile(path, tree, compilation));
        return output;
    }

    private void CollectDeclaredNames(SyntaxTree tree)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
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
        {
            if (!candidate.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(candidate);
            if (!seen.Add(name)) continue;
            try { result.Add(MetadataReference.CreateFromFile(candidate)); }
            catch { /* non-managed or unreadable host assembly: skip */ }
        }
        return result;
    }

    private Dictionary<string, CSharpCompilation> BuildCompilations(HelperInput input, List<MetadataReference> host)
    {
        var byId = new Dictionary<string, ProjectInput>(StringComparer.Ordinal);
        foreach (var project in input.Projects) byId[project.Id] = project;

        // Transitive closure of declared project references, cycle-guarded.
        var closureCache = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> Closure(string id)
        {
            if (closureCache.TryGetValue(id, out var memo)) return memo;
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { id };
            var queue = new Queue<string>();
            if (byId.TryGetValue(id, out var self))
                foreach (var direct in self.References) queue.Enqueue(direct);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!seen.Add(current) || !byId.ContainsKey(current)) continue;
                result.Add(current);
                foreach (var next in byId[current].References) queue.Enqueue(next);
            }
            closureCache[id] = result;
            return result;
        }

        var created = new Dictionary<string, CSharpCompilation>(StringComparer.Ordinal);
        foreach (var project in input.Projects)
        {
            var trees = project.Files.Where(f => treeByPath.ContainsKey(f)).Select(f => treeByPath[f]).ToList();
            created[project.Id] = CSharpCompilation.Create(
                project.Name, trees, host,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        }

        var ordered = TopoOrder(input.Projects, byId);
        foreach (var project in ordered)
        {
            var references = Closure(project.Id)
                .Where(refId => refId != project.Id && created.ContainsKey(refId))
                .Select(refId => (MetadataReference)created[refId].ToMetadataReference())
                .ToList();
            if (references.Count > 0)
                created[project.Id] = created[project.Id].AddReferences(references);
        }

        var compilations = new Dictionary<string, CSharpCompilation>(created, StringComparer.Ordinal);

        var looseTrees = input.LooseFiles.Where(f => treeByPath.ContainsKey(f)).Select(f => treeByPath[f]).ToList();
        if (looseTrees.Count > 0)
        {
            var allRefs = created.Values.Select(c => c.ToMetadataReference()).Cast<MetadataReference>().ToList();
            compilations[""] = CSharpCompilation.Create(
                "archify-loose-files", looseTrees, host.Concat(allRefs),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        }
        return compilations;
    }

    private static List<ProjectInput> TopoOrder(List<ProjectInput> projects, Dictionary<string, ProjectInput> byId)
    {
        // Dependency order first; projects stuck in a declared reference cycle
        // append in input order and lose their cycle-closing references (such
        // cycles cannot compile in reality either).
        var ordered = new List<ProjectInput>();
        var remaining = new List<ProjectInput>(projects);
        var guard = projects.Count * (projects.Count + 2);
        while (remaining.Count > 0 && guard > 0)
        {
            guard -= 1;
            var ready = remaining.Where(project => project.References.All(AlreadyOrdered)).ToList();
            if (ready.Count == 0) ready.Add(remaining[0]);
            foreach (var project in ready)
            {
                ordered.Add(project);
                remaining.Remove(project);
            }
        }
        return ordered;

        bool AlreadyOrdered(string reference)
            => !byId.ContainsKey(reference) || ordered.Any(project => project.Id == reference);
    }

    private FileOutput AnalyzeFile(string path, SyntaxTree tree, CSharpCompilation compilation)
    {
        var result = new FileOutput { Path = path };
        var root = tree.GetRoot();

        var syntaxError = tree.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .OrderBy(d => d.Location.SourceSpan.Start)
            .Select(d => d.GetMessage())
            .FirstOrDefault();
        if (syntaxError != null)
        {
            result.SyntaxError = syntaxError;
            return result; // parse-error files keep their file record but contribute no imports
        }

        var model = compilation.GetSemanticModel(tree);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in root.DescendantNodes().Where(IsReferenceCandidate))
        {
            ISymbol? symbol = null;
            ImmutableArray<ISymbol> candidates = ImmutableArray<ISymbol>.Empty;
            try
            {
                var info = model.GetSymbolInfo(node);
                symbol = info.Symbol;
                candidates = info.CandidateReason != CandidateReason.None ? info.CandidateSymbols : ImmutableArray<ISymbol>.Empty;
            }
            catch { continue; }

            if (symbol != null)
            {
                var type = UnwrapType(symbol);
                if (type != null) RecordTypeReference(result, seen, node, type);
            }
            else if (candidates.Length > 0)
            {
                var sourceTypes = candidates.Select(UnwrapType).Where(t => t != null)
                    .SelectMany(t => SourceFiles(t!)).Distinct(StringComparer.Ordinal).ToList();
                if (sourceTypes.Count == 1)
                {
                    var type = candidates.Select(UnwrapType).First(t => t != null)!;
                    RecordTypeReference(result, seen, node, type);
                }
                else if (sourceTypes.Count > 1)
                {
                    RecordUnresolved(result, seen, node, "ambiguous");
                }
            }
            else
            {
                RecordUnbound(result, seen, node);
            }
        }

        result.Functions = FunctionMeasurement.Measure(path, root, textByPath[path]);
        return result;
    }

    private void RecordTypeReference(FileOutput result, HashSet<string> seen, SyntaxNode node, INamedTypeSymbol type)
    {
        var definition = type.OriginalDefinition;
        var targets = SourceFiles(definition).Where(f => f != result.Path).Distinct(StringComparer.Ordinal).ToList();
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
        return declaredNamespaces.Any(ns => ns.StartsWith(firstSegment + ".", StringComparison.Ordinal)
            || written.StartsWith(ns + ".", StringComparison.Ordinal));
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
        // dotted chain, so "ServiceB" inside "Beta.ServiceB" classifies as Beta.
        SyntaxNode current = node;
        while (current.Parent is QualifiedNameSyntax) current = current.Parent;
        while (current.Parent is MemberAccessExpressionSyntax access && access.Expression == current)
            current = access;
        var text = current.ToString();
        return text.Length > 120 ? text.Substring(0, 120) : text;
    }

    private static INamedTypeSymbol? UnwrapType(ISymbol symbol)
    {
        return symbol switch
        {
            INamedTypeSymbol type => type,
            IMethodSymbol method => method.ContainingType,
            IPropertySymbol property => property.ContainingType,
            IFieldSymbol field => field.ContainingType,
            IEventSymbol evt => evt.ContainingType,
            IAliasSymbol alias => alias.Target as INamedTypeSymbol,
            _ => null,
        };
    }
}
