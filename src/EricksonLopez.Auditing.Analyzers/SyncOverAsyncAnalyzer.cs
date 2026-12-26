// Copyright © Erickson Lopez. MIT License.
using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace EricksonLopez.Auditing.Analyzers
{
    /// <summary>
    /// Provides diagnostic analysis to detect synchronous blocking (sync-over-async) calls on asynchronous auditing operations.
    /// </summary>
    /// <remarks>
    /// Emits rule <see cref="DiagnosticId"/> (<c>AUD004</c>) whenever a caller synchronously blocks on a <c>Task</c>, <c>ValueTask</c>,
    /// or configured awaitable returned by an <c>EricksonLopez.Auditing</c> method via <c>.Result</c>, <c>.Wait()</c>, or
    /// <c>.GetAwaiter().GetResult()</c>.
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class SyncOverAsyncAnalyzer : DiagnosticAnalyzer
    {
        /// <summary>
        /// Gets the diagnostic rule identifier for sync-over-async blocking on auditing operations.
        /// </summary>
        public const string DiagnosticId = "AUD004";

        private static readonly LocalizableString _title = "Do not block synchronously on asynchronous auditing operations";
        private static readonly LocalizableString _messageFormat = "Synchronous blocking via '{0}' on asynchronous auditing operation '{1}' can cause thread-pool starvation and deadlocks; use 'await' instead";
        private static readonly LocalizableString _description = "Auditing operations are asynchronous by design. Blocking synchronously with .Result, .Wait(), or .GetAwaiter().GetResult() risks deadlocks and thread-pool starvation.";
        private const string _category = "Reliability";

        private static readonly DiagnosticDescriptor _rule = new(
            DiagnosticId,
            _title,
            _messageFormat,
            _category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: _description,
            helpLinkUri: "https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/analyzers.md#aud004");

        /// <inheritdoc/>
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(_rule);

        /// <inheritdoc/>
        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeMemberAccess, SyntaxKind.SimpleMemberAccessExpression);
            context.RegisterSyntaxNodeAction(AnalyzeInvocation, SyntaxKind.InvocationExpression);
        }

        private static void AnalyzeMemberAccess(SyntaxNodeAnalysisContext context)
        {
            var memberAccess = (MemberAccessExpressionSyntax)context.Node;
            if (memberAccess.Name.Identifier.ValueText != "Result")
                return;

            if (!IsAwaitableTaskType(context.SemanticModel.GetTypeInfo(memberAccess.Expression, context.CancellationToken).Type))
                return;

            if (TryGetAuditingInvocation(memberAccess.Expression, context.SemanticModel, context.CancellationToken, out var auditingMethodName))
            {
                var diagnostic = Diagnostic.Create(_rule, memberAccess.Name.GetLocation(), "Result", auditingMethodName);
                context.ReportDiagnostic(diagnostic);
            }
        }

        private static void AnalyzeInvocation(SyntaxNodeAnalysisContext context)
        {
            var invocation = (InvocationExpressionSyntax)context.Node;
            if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
                return;

            var methodName = memberAccess.Name.Identifier.ValueText;
            if (methodName == "Wait")
            {
                if (!IsAwaitableTaskType(context.SemanticModel.GetTypeInfo(memberAccess.Expression, context.CancellationToken).Type))
                    return;

                if (TryGetAuditingInvocation(memberAccess.Expression, context.SemanticModel, context.CancellationToken, out var auditingMethodName))
                {
                    var diagnostic = Diagnostic.Create(_rule, memberAccess.Name.GetLocation(), "Wait()", auditingMethodName);
                    context.ReportDiagnostic(diagnostic);
                }
            }
            else if (methodName == "GetResult")
            {
                if (memberAccess.Expression is InvocationExpressionSyntax getAwaiterInvocation &&
                    getAwaiterInvocation.Expression is MemberAccessExpressionSyntax getAwaiterAccess &&
                    getAwaiterAccess.Name.Identifier.ValueText == "GetAwaiter")
                {
                    var awaiterTarget = getAwaiterAccess.Expression;
                    if (!IsAwaitableTaskType(context.SemanticModel.GetTypeInfo(awaiterTarget, context.CancellationToken).Type))
                        return;

                    if (TryGetAuditingInvocation(awaiterTarget, context.SemanticModel, context.CancellationToken, out var auditingMethodName))
                    {
                        var diagnostic = Diagnostic.Create(_rule, memberAccess.Name.GetLocation(), "GetAwaiter().GetResult()", auditingMethodName);
                        context.ReportDiagnostic(diagnostic);
                    }
                }
            }
        }

        private static bool IsAwaitableTaskType(ITypeSymbol? typeSymbol)
        {
            if (typeSymbol is null)
                return false;

            var name = typeSymbol.Name;
            var ns = typeSymbol.ContainingNamespace?.ToDisplayString();
            if (ns == "System.Threading.Tasks" && (name == "Task" || name == "ValueTask"))
            {
                return true;
            }

            if (ns == "System.Runtime.CompilerServices" &&
                (name == "ConfiguredTaskAwaitable" || name == "ConfiguredValueTaskAwaitable"))
            {
                return true;
            }

            return false;
        }

        private static bool TryGetAuditingInvocation(
            ExpressionSyntax expression,
            SemanticModel semanticModel,
            System.Threading.CancellationToken cancellationToken,
            out string auditingMethodName)
        {
            auditingMethodName = string.Empty;
            expression = UnwrapAwaitableAdaptations(expression);

            if (expression is IdentifierNameSyntax identifier &&
                semanticModel.GetSymbolInfo(identifier, cancellationToken).Symbol is ILocalSymbol localSymbol)
            {
                var resolvedExpr = ResolveLocalVariableInitializerOrAssignment(identifier, localSymbol, semanticModel, cancellationToken);
                if (resolvedExpr is null)
                {
                    return false;
                }

                expression = UnwrapAwaitableAdaptations(resolvedExpr);
            }

            if (expression is InvocationExpressionSyntax targetInvocation &&
                semanticModel.GetSymbolInfo(targetInvocation, cancellationToken).Symbol is IMethodSymbol methodSymbol)
            {
                if (!IsAwaitableTaskType(methodSymbol.ReturnType))
                {
                    return false;
                }

                var ns = methodSymbol.ContainingNamespace?.ToDisplayString();
                if (ns is not null &&
                    (ns.Equals("EricksonLopez.Auditing", StringComparison.Ordinal) ||
                     ns.StartsWith("EricksonLopez.Auditing.", StringComparison.Ordinal)))
                {
                    auditingMethodName = methodSymbol.Name;
                    return true;
                }
            }

            return false;
        }

        private static ExpressionSyntax UnwrapAwaitableAdaptations(ExpressionSyntax expression)
        {
            while (true)
            {
                if (expression is ParenthesizedExpressionSyntax paren)
                {
                    expression = paren.Expression;
                    continue;
                }

                if (expression is InvocationExpressionSyntax inv &&
                    inv.Expression is MemberAccessExpressionSyntax ma &&
                    (ma.Name.Identifier.ValueText == "ConfigureAwait" || ma.Name.Identifier.ValueText == "AsTask"))
                {
                    expression = ma.Expression;
                    continue;
                }

                break;
            }

            return expression;
        }

        private static ExpressionSyntax? ResolveLocalVariableInitializerOrAssignment(
            IdentifierNameSyntax usage,
            ILocalSymbol localSymbol,
            SemanticModel semanticModel,
            System.Threading.CancellationToken cancellationToken)
        {
            var syntaxRef = localSymbol.DeclaringSyntaxReferences;
            if (syntaxRef.Length == 0)
                return null;

            var declarator = syntaxRef[0].GetSyntax(cancellationToken) as VariableDeclaratorSyntax;
            ExpressionSyntax? candidate = declarator?.Initializer?.Value;

            // Check enclosing block for reassignments prior to usage
            var usagePos = usage.SpanStart;
            SyntaxNode? scopeRoot = declarator?.FirstAncestorOrSelf<BlockSyntax>() as SyntaxNode
                ?? usage.FirstAncestorOrSelf<BlockSyntax>();

            if (scopeRoot is not null)
            {
                foreach (var node in scopeRoot.DescendantNodes())
                {
                    if (node.SpanStart >= usagePos)
                        continue;

                    if (node is AssignmentExpressionSyntax assign &&
                        assign.Left is IdentifierNameSyntax assignId &&
                        SymbolEqualityComparer.Default.Equals(semanticModel.GetSymbolInfo(assignId, cancellationToken).Symbol, localSymbol))
                    {
                        candidate = assign.Right;
                    }
                }
            }

            return candidate;
        }
    }
}
