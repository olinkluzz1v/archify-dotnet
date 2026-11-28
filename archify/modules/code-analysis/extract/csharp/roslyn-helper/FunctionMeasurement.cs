using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Archify.RoslynHelper;

// Function-level measurements aligned with Archify's other extractors so the
// shared thresholds mean the same thing in every language.
//
// Cyclomatic complexity: 1 for the function, +1 for each if (else-if included),
// conditional expression, for/foreach/while/do loop, catch clause, non-default
// switch label, non-discard switch-expression arm, and each &&, ||, ?? and ??=.
// Pattern combinators (and/or/not) and when-clauses are not counted in this
// revision: the measurement is conservative and documented.
//
// Nesting: deepest stack of if/loop/switch/try/using/lock blocks inside the
// body. An else-if stays at its if's depth, a catch at its try's depth.
//
// What is a function: methods, constructors, destructors, operators, accessors,
// expression-bodied properties and indexers, and local functions, each with a
// body or expression body. Lambdas fold into the containing function (like JS
// anonymous callbacks). Top-level statements measure as one synthesized
// function per file. Lambdas in field or auto-property initializers are not
// measured in this revision.
public static class FunctionMeasurement
{
    public static List<FunctionOutput> Measure(SyntaxNode root, SourceText text)
    {
        var collector = new Collector(text);
        collector.Visit(root);
        return collector.Functions.OrderBy(f => f.Line).ThenBy(f => f.Qualname, StringComparer.Ordinal).ToList();
    }

    private sealed class MeasurementTarget
    {
        public required SyntaxNode Node { get; init; }
        public required string Name { get; init; }
        public string Prefix { get; set; } = "";
        public string? Kind { get; init; }
        public TextSpan? Span { get; init; }
        public BlockSyntax? Body { get; init; }
        public ArrowExpressionClauseSyntax? ExpressionBody { get; init; }
        public string Qualname => Prefix + Name;
        public string LocalPrefix => Qualname + ".<locals>.";
        public string OutputKind => Kind ?? Node.Kind().ToString();
        public TextSpan OutputSpan => Span ?? Node.Span;
    }

    private sealed class Collector
    {
        private readonly SourceText text;
        private readonly List<FunctionOutput> functions = new();

        public Collector(SourceText text) { this.text = text; }

        public List<FunctionOutput> Functions => functions;

        public void Visit(SyntaxNode node) => Walk(node, "");

        private void Walk(SyntaxNode node, string prefix)
        {
            var target = TargetFor(node);
            if (target != null)
            {
                target.Prefix = prefix;
                Measure(target);
            }
            if (node is CompilationUnitSyntax unit) MeasureTopLevel(unit);
            var childPrefix = target?.LocalPrefix ?? ScopePrefix(node, prefix);
            foreach (var child in node.ChildNodes())
                Walk(child, childPrefix);
        }

        private static string ScopePrefix(SyntaxNode node, string prefix)
        {
            if (node is BaseNamespaceDeclarationSyntax ns)
                return prefix + ns.Name + ".";
            if (node is BaseTypeDeclarationSyntax type && !string.IsNullOrEmpty(type.Identifier.ValueText))
                return prefix + type.Identifier.ValueText + ".";
            return prefix;
        }

        private static MeasurementTarget? TargetFor(SyntaxNode node)
        {
            return MethodTarget(node)
                ?? ConstructorTarget(node)
                ?? DestructorTarget(node)
                ?? OperatorTarget(node)
                ?? ConversionTarget(node)
                ?? AccessorTarget(node)
                ?? PropertyTarget(node)
                ?? LocalFunctionTarget(node);
        }

        private static MeasurementTarget? MethodTarget(SyntaxNode node)
        {
            if (node is not MethodDeclarationSyntax method || !Implemented(method)) return null;
            return MethodMeasurement(method, method.Identifier.ValueText);
        }

        private static MeasurementTarget? ConstructorTarget(SyntaxNode node)
        {
            if (node is not ConstructorDeclarationSyntax ctor || !Implemented(ctor)) return null;
            return MethodMeasurement(ctor, ctor.Identifier.ValueText);
        }

        private static MeasurementTarget? DestructorTarget(SyntaxNode node)
        {
            if (node is not DestructorDeclarationSyntax dtor || !Implemented(dtor)) return null;
            return MethodMeasurement(dtor, "~" + dtor.Identifier.ValueText);
        }

        private static MeasurementTarget? OperatorTarget(SyntaxNode node)
        {
            if (node is not OperatorDeclarationSyntax op || !Implemented(op)) return null;
            return MethodMeasurement(op, "operator " + op.OperatorToken.ValueText);
        }

        private static MeasurementTarget? ConversionTarget(SyntaxNode node)
        {
            if (node is not ConversionOperatorDeclarationSyntax conv || !Implemented(conv)) return null;
            return MethodMeasurement(conv, conv.ImplicitOrExplicitKeyword.ValueText + " operator " + conv.Type);
        }

        private static MeasurementTarget MethodMeasurement(BaseMethodDeclarationSyntax node, string name)
        {
            return new MeasurementTarget
            {
                Node = node,
                Name = name,
                Body = node.Body,
                ExpressionBody = node.ExpressionBody,
            };
        }

        private static MeasurementTarget? AccessorTarget(SyntaxNode node)
        {
            if (node is not AccessorDeclarationSyntax accessor || !Implemented(accessor)) return null;
            return new MeasurementTarget
            {
                Node = accessor,
                Name = AccessorName(accessor),
                Body = accessor.Body,
                ExpressionBody = accessor.ExpressionBody,
            };
        }

        private static string AccessorName(AccessorDeclarationSyntax accessor)
        {
            var owner = accessor.FirstAncestorOrSelf<BasePropertyDeclarationSyntax>();
            var ownerName = owner switch
            {
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                IndexerDeclarationSyntax => "this",
                EventDeclarationSyntax evt => evt.Identifier.ValueText,
                _ => "accessor",
            };
            return ownerName + "." + accessor.Keyword.ValueText;
        }

        private static MeasurementTarget? PropertyTarget(SyntaxNode node)
        {
            if (node is PropertyDeclarationSyntax property && property.ExpressionBody != null)
                return ExpressionPropertyMeasurement(property, property.Identifier.ValueText, property.ExpressionBody);
            if (node is IndexerDeclarationSyntax indexer && indexer.ExpressionBody != null)
                return ExpressionPropertyMeasurement(indexer, "this", indexer.ExpressionBody);
            return null;
        }

        private static MeasurementTarget ExpressionPropertyMeasurement(
            SyntaxNode node, string ownerName, ArrowExpressionClauseSyntax expressionBody)
        {
            return new MeasurementTarget
            {
                Node = node,
                Name = ownerName + ".get",
                ExpressionBody = expressionBody,
            };
        }

        private static MeasurementTarget? LocalFunctionTarget(SyntaxNode node)
        {
            if (node is not LocalFunctionStatementSyntax local || !Implemented(local)) return null;
            return new MeasurementTarget
            {
                Node = local,
                Name = local.Identifier.ValueText,
                Body = local.Body,
                ExpressionBody = local.ExpressionBody,
            };
        }

        private static bool Implemented(BaseMethodDeclarationSyntax node)
            => node.Body != null || node.ExpressionBody != null;

        private static bool Implemented(AccessorDeclarationSyntax node)
            => node.Body != null || node.ExpressionBody != null;

        private static bool Implemented(LocalFunctionStatementSyntax node)
            => node.Body != null || node.ExpressionBody != null;

        private void MeasureTopLevel(CompilationUnitSyntax unit)
        {
            var globals = unit.Members.OfType<GlobalStatementSyntax>().ToList();
            if (globals.Count == 0) return;
            var span = TextSpan.FromBounds(globals.First().Span.Start, globals.Last().Span.End);
            var counter = new Counter();
            foreach (var statement in globals) counter.VisitForMeasurement(statement);
            var target = new MeasurementTarget
            {
                Node = unit,
                Prefix = "",
                Name = "<top-level>",
                Kind = "TopLevelStatements",
                Span = span,
            };
            functions.Add(BuildOutput(target, counter));
        }

        private void Measure(MeasurementTarget target)
        {
            var counter = new Counter();
            if (target.Body != null) counter.VisitForMeasurement(target.Body);
            if (target.ExpressionBody != null) counter.VisitForMeasurement(target.ExpressionBody);
            functions.Add(BuildOutput(target, counter));
        }

        private FunctionOutput BuildOutput(MeasurementTarget target, Counter counter)
        {
            var lineSpan = text.Lines.GetLinePositionSpan(target.OutputSpan);
            var startLine = lineSpan.Start.Line + 1;
            return new FunctionOutput
            {
                Name = target.Name,
                Qualname = target.Qualname,
                SyntaxKind = target.OutputKind,
                Line = startLine,
                Column = lineSpan.Start.Character + 1,
                EndLine = lineSpan.End.Line + 1,
                EndColumn = lineSpan.End.Character + 1,
                Complexity = counter.Complexity,
                Nesting = counter.DeepestNesting,
                // Without any nesting construct there is no deepest point: the
                // contract expects the function's own start line.
                DeepestLine = counter.DeepestNesting == 0 ? startLine : counter.DeepestLine + 1,
            };
        }
    }

    // Walks one function body counting branch points and nesting depth. Nested
    // local functions are skipped: they measure separately and must not double
    // count here. Lambdas and anonymous methods are walked into: they fold into
    // the containing function.
    private sealed class Counter
    {
        private static readonly HashSet<SyntaxKind> NestingKinds = new()
        {
            SyntaxKind.IfStatement,
            SyntaxKind.ForStatement,
            SyntaxKind.ForEachStatement,
            SyntaxKind.ForEachVariableStatement,
            SyntaxKind.WhileStatement,
            SyntaxKind.DoStatement,
            SyntaxKind.SwitchStatement,
            SyntaxKind.TryStatement,
            SyntaxKind.CatchClause,
            SyntaxKind.FinallyClause,
            SyntaxKind.UsingStatement,
            SyntaxKind.LockStatement,
        };

        private static readonly HashSet<SyntaxKind> BranchKinds = new()
        {
            SyntaxKind.IfStatement,
            SyntaxKind.ConditionalExpression,
            SyntaxKind.ForStatement,
            SyntaxKind.ForEachStatement,
            SyntaxKind.ForEachVariableStatement,
            SyntaxKind.WhileStatement,
            SyntaxKind.DoStatement,
            SyntaxKind.CatchClause,
            SyntaxKind.CaseSwitchLabel,
            SyntaxKind.CasePatternSwitchLabel,
            SyntaxKind.LogicalAndExpression,
            SyntaxKind.LogicalOrExpression,
            SyntaxKind.CoalesceExpression,
            SyntaxKind.CoalesceAssignmentExpression,
        };

        public int Complexity { get; private set; } = 1;
        public int DeepestNesting { get; private set; }
        public int DeepestLine { get; private set; }

        public void VisitForMeasurement(SyntaxNode node) => Walk(node, depth: 0);

        private void Walk(SyntaxNode node, int depth)
        {
            if (node is LocalFunctionStatementSyntax) return;
            var walkedDepth = ApplyBranchPoint(node, depth);
            foreach (var child in node.ChildNodes())
                Walk(child, ChildDepth(node, child, walkedDepth));
        }

        private static int ChildDepth(SyntaxNode parent, SyntaxNode child, int depth)
        {
            if (IsElseIf(parent, child)) return depth - 1;
            if (IsTryHandler(parent, child)) return depth - 1;
            return depth;
        }

        private static bool IsElseIf(SyntaxNode parent, SyntaxNode child)
            => parent is ElseClauseSyntax && child is IfStatementSyntax;

        private static bool IsTryHandler(SyntaxNode parent, SyntaxNode child)
            => parent is TryStatementSyntax && child is CatchClauseSyntax or FinallyClauseSyntax;

        private int ApplyBranchPoint(SyntaxNode node, int depth)
        {
            var nesting = IsNestingConstruct(node);
            var result = nesting ? depth + 1 : depth;
            if (nesting) UpdateDeepest(node, result);
            if (IsBranchPoint(node)) Complexity += 1;
            return result;
        }

        private void UpdateDeepest(SyntaxNode node, int depth)
        {
            if (depth <= DeepestNesting) return;
            DeepestNesting = depth;
            DeepestLine = node.GetLocation().GetLineSpan().StartLinePosition.Line;
        }

        private static bool IsNestingConstruct(SyntaxNode node)
            => NestingKinds.Contains(node.Kind());

        private static bool IsBranchPoint(SyntaxNode node)
        {
            if (BranchKinds.Contains(node.Kind())) return true;
            if (node is not SwitchExpressionArmSyntax arm) return false;
            return arm.Pattern is not DiscardPatternSyntax;
        }
    }
}
