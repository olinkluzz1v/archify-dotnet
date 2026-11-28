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
// and local functions, each with a body or expression body. Lambdas fold into
// the containing function (like JS anonymous callbacks). Top-level statements
// measure as one synthesized function per file. Lambdas in field or property
// initializers are not measured in this revision.
public static class FunctionMeasurement
{
    public static List<FunctionOutput> Measure(string path, SyntaxNode root, SourceText text)
    {
        var collector = new Collector(text);
        collector.Visit(root);
        return collector.Functions.OrderBy(f => f.Line).ThenBy(f => f.Qualname, StringComparer.Ordinal).ToList();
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
            var childPrefix = prefix;
            switch (node)
            {
                case BaseNamespaceDeclarationSyntax ns:
                    childPrefix = prefix + ns.Name + ".";
                    break;
                case BaseTypeDeclarationSyntax type when !string.IsNullOrEmpty(type.Identifier.ValueText):
                    childPrefix = prefix + type.Identifier.ValueText + ".";
                    break;
                case MethodDeclarationSyntax method when HasImplementation(method.Body, method.ExpressionBody):
                    Measure(method, prefix, method.Identifier.ValueText, method.Body, method.ExpressionBody, method);
                    childPrefix = prefix + method.Identifier.ValueText + ".<locals>.";
                    break;
                case ConstructorDeclarationSyntax ctor:
                    Measure(ctor, prefix, ctor.Identifier.ValueText, ctor.Body, ctor.ExpressionBody, ctor);
                    childPrefix = prefix + ctor.Identifier.ValueText + ".<locals>.";
                    break;
                case DestructorDeclarationSyntax dtor:
                    Measure(dtor, prefix, "~" + dtor.Identifier.ValueText, dtor.Body, dtor.ExpressionBody, dtor);
                    break;
                case OperatorDeclarationSyntax op:
                    Measure(op, prefix, "operator " + op.OperatorToken.ValueText, op.Body, op.ExpressionBody, op);
                    break;
                case ConversionOperatorDeclarationSyntax conv:
                    Measure(conv, prefix, conv.ImplicitOrExplicitKeyword.ValueText + " operator " + conv.Type, conv.Body, conv.ExpressionBody, conv);
                    break;
                case AccessorDeclarationSyntax accessor:
                    MeasureAccessor(accessor, prefix);
                    return; // accessor bodies cannot nest further measurable functions except local functions
                case LocalFunctionStatementSyntax local:
                    Measure(local, prefix, local.Identifier.ValueText, local.Body, local.ExpressionBody, local);
                    childPrefix = prefix + local.Identifier.ValueText + ".<locals>.";
                    break;
                case CompilationUnitSyntax unit when unit.Members.OfType<GlobalStatementSyntax>().Any():
                    MeasureTopLevel(unit, text);
                    break;
            }
            foreach (var child in node.ChildNodes())
                Walk(child, childPrefix);
        }

        private void MeasureAccessor(AccessorDeclarationSyntax accessor, string prefix)
        {
            if (!HasImplementation(accessor.Body, accessor.ExpressionBody)) return;
            var owner = accessor.FirstAncestorOrSelf<BasePropertyDeclarationSyntax>();
            var ownerName = owner switch
            {
                PropertyDeclarationSyntax property => property.Identifier.ValueText,
                IndexerDeclarationSyntax => "this",
                EventDeclarationSyntax evt => evt.Identifier.ValueText,
                _ => "accessor",
            };
            var name = ownerName + "." + accessor.Keyword.ValueText;
            Measure(accessor, prefix, name, accessor.Body, accessor.ExpressionBody, accessor);
            foreach (var child in accessor.ChildNodes().OfType<LocalFunctionStatementSyntax>())
                Walk(child, prefix + name + ".<locals>.");
        }

        private void MeasureTopLevel(CompilationUnitSyntax unit, SourceText text)
        {
            var globals = unit.Members.OfType<GlobalStatementSyntax>().ToList();
            if (globals.Count == 0) return;
            var span = TextSpan.FromBounds(globals.First().Span.Start, globals.Last().Span.End);
            var counter = new Counter();
            foreach (var statement in globals) counter.VisitForMeasurement(statement, insideNestedLocalFunction: false);
            functions.Add(BuildOutput("<top-level>", "<top-level>", "TopLevelStatements", span, text, counter));
        }

        private void Measure(SyntaxNode node, string prefix, string name, BlockSyntax? body, ArrowExpressionClauseSyntax? expressionBody, SyntaxNode whole)
        {
            var counter = new Counter();
            if (body != null) counter.VisitForMeasurement(body, insideNestedLocalFunction: false);
            if (expressionBody != null) counter.VisitForMeasurement(expressionBody, insideNestedLocalFunction: false);
            functions.Add(BuildOutput(name, prefix + name, node.Kind().ToString(), whole.Span, text, counter));
        }

        private FunctionOutput BuildOutput(string name, string qualname, string kind, TextSpan span, SourceText text, Counter counter)
        {
            var lineSpan = text.Lines.GetLinePositionSpan(span);
            var startLine = lineSpan.Start.Line + 1;
            return new FunctionOutput
            {
                Name = name,
                Qualname = qualname,
                SyntaxKind = kind,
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

        private static bool HasImplementation(BlockSyntax? body, ArrowExpressionClauseSyntax? expressionBody)
            => body != null || expressionBody != null;
    }

    // Walks one function body counting branch points and nesting depth. Nested
    // local functions are skipped: they measure separately and must not double
    // count here. Lambdas and anonymous methods are walked into: they fold into
    // the containing function.
    private sealed class Counter
    {
        public int Complexity { get; private set; } = 1;
        public int DeepestNesting { get; private set; }
        public int DeepestLine { get; private set; }

        public void VisitForMeasurement(SyntaxNode node, bool insideNestedLocalFunction)
            => Walk(node, depth: 0, insideNestedLocalFunction);

        private void Walk(SyntaxNode node, int depth, bool insideNestedLocalFunction)
        {
            if (node is LocalFunctionStatementSyntax)
            {
                if (insideNestedLocalFunction) return;
                // A nested local function measures on its own; its contents are
                // excluded here entirely.
                return;
            }
            depth = ApplyBranchPoint(node, depth);
            foreach (var child in node.ChildNodes())
            {
                var childDepth = depth;
                if (node is ElseClauseSyntax && child is IfStatementSyntax)
                    childDepth = depth - 1; // else-if stays at its if's depth
                if (node is TryStatementSyntax && child is CatchClauseSyntax or FinallyClauseSyntax)
                    childDepth = depth - 1; // catch/finally stay at their try's depth
                Walk(child, childDepth, insideNestedLocalFunction);
            }
        }

        private int ApplyBranchPoint(SyntaxNode node, int depth)
        {
            var result = depth;
            if (IsNestingConstruct(node))
            {
                result = depth + 1;
                if (result > DeepestNesting)
                {
                    DeepestNesting = result;
                    DeepestLine = node.GetLocation().GetLineSpan().StartLinePosition.Line;
                }
            }
            if (IsBranchPoint(node)) Complexity += 1;
            return result;
        }

        private static bool IsNestingConstruct(SyntaxNode node)
        {
            // Catch and finally count as constructs so their correction (walked
            // one level below the try) lands their contents back at the try's
            // own depth, matching the cross-language policy.
            return node is IfStatementSyntax
                or ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax
                or WhileStatementSyntax or DoStatementSyntax
                or SwitchStatementSyntax or TryStatementSyntax
                or CatchClauseSyntax or FinallyClauseSyntax
                or UsingStatementSyntax or LockStatementSyntax;
        }

        private static bool IsBranchPoint(SyntaxNode node)
        {
            switch (node)
            {
                case IfStatementSyntax:
                case ConditionalExpressionSyntax:
                case ForStatementSyntax or ForEachStatementSyntax or ForEachVariableStatementSyntax:
                case WhileStatementSyntax or DoStatementSyntax:
                case CatchClauseSyntax:
                case CaseSwitchLabelSyntax or CasePatternSwitchLabelSyntax:
                    return true;
                case SwitchExpressionArmSyntax arm:
                    return arm.Pattern is not DiscardPatternSyntax;
                case BinaryExpressionSyntax binary:
                    return binary.IsKind(SyntaxKind.LogicalAndExpression)
                        || binary.IsKind(SyntaxKind.LogicalOrExpression)
                        || binary.IsKind(SyntaxKind.CoalesceExpression);
                case AssignmentExpressionSyntax assignment:
                    return assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression);
                default:
                    return false;
            }
        }
    }
}
