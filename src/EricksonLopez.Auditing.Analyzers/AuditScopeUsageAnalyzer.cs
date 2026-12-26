// Copyright © Erickson Lopez. MIT License.
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace EricksonLopez.Auditing.Analyzers
{
    /// <summary>
    /// Provides diagnostic analysis to ensure that <c>AuditScope</c> instances are captured in using statements or deterministically disposed.
    /// </summary>
    /// <remarks>
    /// Emits rule <see cref="DiagnosticId"/> (<c>AUD001</c>) whenever <c>AuditScope.Begin</c> is invoked without a deterministic
    /// disposal path (<see langword="using"/> statement or declaration, <c>Dispose()</c> call, <c>try</c>/<c>finally</c> cleanup,
    /// or ownership transfer via return/field assignment).
    /// </remarks>
    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    public sealed class AuditScopeUsageAnalyzer : DiagnosticAnalyzer
    {
        /// <summary>
        /// Gets the diagnostic rule identifier for uncaptured audit scopes.
        /// </summary>
        public const string DiagnosticId = "AUD001";

        private static readonly LocalizableString _title = "AuditScope must be disposed";
        private static readonly LocalizableString _messageFormat = "The AuditScope returned by '{0}' must be captured in a 'using' statement or declaration to prevent memory and context leaks";
        private static readonly LocalizableString _description = "AuditScope uses AsyncLocal under the hood. Failing to dispose it will leak context into the surrounding asynchronous control flow.";
        private const string _category = "Usage";

        private static readonly DiagnosticDescriptor _rule = new(
            DiagnosticId,
            _title,
            _messageFormat,
            _category,
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: _description,
            helpLinkUri: "https://github.com/ericksonlopezf/dotnet-auditing/blob/main/docs/analyzers.md#aud001");

        /// <inheritdoc/>
        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(_rule);

        /// <inheritdoc/>
        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(AnalyzeNode, SyntaxKind.InvocationExpression);
        }

        private static void AnalyzeNode(SyntaxNodeAnalysisContext context)
        {
            var invocationExpr = (InvocationExpressionSyntax)context.Node;

            if (context.SemanticModel.GetSymbolInfo(invocationExpr, context.CancellationToken).Symbol is not IMethodSymbol methodSymbol)
                return;

            if (methodSymbol.Name != "Begin")
                return;

            var auditScopeType = context.Compilation.GetTypeByMetadataName("EricksonLopez.Auditing.AuditScope");
            if (auditScopeType is null || !SymbolEqualityComparer.Default.Equals(methodSymbol.ContainingType, auditScopeType))
                return;

            var topExpr = UnwrapChainedAndConditionalParents(invocationExpr);

            // Case 1: Directly in `using (AuditScope.Begin())`
            if (topExpr.Parent is UsingStatementSyntax usingStmt && usingStmt.Expression == topExpr)
            {
                return;
            }

            // Case 2: Ownership transferred via return, arrow expression, yield, or argument
            if (topExpr.Parent is ReturnStatementSyntax or ArrowExpressionClauseSyntax or YieldStatementSyntax or ArgumentSyntax)
            {
                return;
            }

            // Case 3: Assigned via `=` to a field/property or local variable
            if (topExpr.Parent is AssignmentExpressionSyntax assignment && assignment.Right == topExpr)
            {
                var leftSymbol = context.SemanticModel.GetSymbolInfo(assignment.Left, context.CancellationToken).Symbol;
                if (leftSymbol is IFieldSymbol or IPropertySymbol)
                {
                    return;
                }

                if (leftSymbol is ILocalSymbol assignedLocal &&
                    assignment.Parent is ExpressionStatementSyntax assignStmt &&
                    assignStmt.Parent is BlockSyntax assignBlock &&
                    IsDisposedOrReturnedInBlock(assignBlock, assignStmt, assignedLocal, auditScopeType, context.SemanticModel, context.CancellationToken))
                {
                    return;
                }
            }

            // Case 4: In a variable declarator `using (var scope = AuditScope.Begin())`, `using var scope = AuditScope.Begin();`,
            // or `var scope = AuditScope.Begin();` followed by guaranteed disposal or return in the same block
            if (topExpr.Parent is EqualsValueClauseSyntax equalsClause &&
                equalsClause.Parent is VariableDeclaratorSyntax declarator &&
                declarator.Parent is VariableDeclarationSyntax declaration)
            {
                if (declaration.Parent is UsingStatementSyntax usingDeclStmt && usingDeclStmt.Declaration == declaration)
                {
                    return;
                }

                if (declaration.Parent is LocalDeclarationStatementSyntax localDecl)
                {
                    if (localDecl.UsingKeyword.IsKind(SyntaxKind.UsingKeyword))
                    {
                        return;
                    }

                    if (localDecl.Parent is BlockSyntax enclosingBlock &&
                        context.SemanticModel.GetDeclaredSymbol(declarator, context.CancellationToken) is ILocalSymbol localSymbol &&
                        IsDisposedOrReturnedInBlock(enclosingBlock, localDecl, localSymbol, auditScopeType, context.SemanticModel, context.CancellationToken))
                    {
                        return;
                    }
                }
            }

            var diagnostic = Diagnostic.Create(_rule, invocationExpr.GetLocation(), methodSymbol.Name);
            context.ReportDiagnostic(diagnostic);
        }

        private static ExpressionSyntax UnwrapChainedAndConditionalParents(ExpressionSyntax expr)
        {
            var topExpr = expr;
            while (topExpr.Parent is not null)
            {
                if (topExpr.Parent is ParenthesizedExpressionSyntax paren)
                {
                    topExpr = paren;
                }
                else if (topExpr.Parent is MemberAccessExpressionSyntax memberAccess &&
                         memberAccess.Expression == topExpr &&
                         memberAccess.Parent is InvocationExpressionSyntax chainedInvocation)
                {
                    topExpr = chainedInvocation;
                }
                else if (topExpr.Parent is ConditionalExpressionSyntax conditional &&
                         (conditional.WhenTrue == topExpr || conditional.WhenFalse == topExpr))
                {
                    topExpr = conditional;
                }
                else if (topExpr.Parent is BinaryExpressionSyntax binary &&
                         binary.IsKind(SyntaxKind.CoalesceExpression) &&
                         (binary.Left == topExpr || binary.Right == topExpr))
                {
                    topExpr = binary;
                }
                else
                {
                    break;
                }
            }

            return topExpr;
        }

        private static bool IsDisposedOrReturnedInBlock(
            BlockSyntax block,
            StatementSyntax anchorStmt,
            ILocalSymbol localSymbol,
            INamedTypeSymbol auditScopeType,
            SemanticModel semanticModel,
            System.Threading.CancellationToken cancellationToken)
        {
            var seenAnchor = false;
            foreach (var stmt in block.Statements)
            {
                if (!seenAnchor)
                {
                    if (stmt == anchorStmt)
                    {
                        seenAnchor = true;
                    }
                    continue;
                }

                if (IsGuaranteedDisposalOrReturn(stmt, localSymbol, auditScopeType, semanticModel, cancellationToken))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsGuaranteedDisposalOrReturn(
            StatementSyntax stmt,
            ILocalSymbol localSymbol,
            INamedTypeSymbol auditScopeType,
            SemanticModel semanticModel,
            System.Threading.CancellationToken cancellationToken)
        {
            // Direct `using (scope) { ... }`
            if (stmt is UsingStatementSyntax usingStmt && usingStmt.Expression is IdentifierNameSyntax idName)
            {
                var sym = semanticModel.GetSymbolInfo(idName, cancellationToken).Symbol;
                if (SymbolEqualityComparer.Default.Equals(sym, localSymbol))
                {
                    return true;
                }
            }

            // Direct `scope.Dispose();` or `scope?.Dispose();`
            if (stmt is ExpressionStatementSyntax exprStmt &&
                IsDisposeInvocationOnLocal(exprStmt.Expression, localSymbol, auditScopeType, semanticModel, cancellationToken))
            {
                return true;
            }

            // Direct `return scope;` (ownership transferred to caller)
            if (stmt is ReturnStatementSyntax returnStmt && returnStmt.Expression is IdentifierNameSyntax retId)
            {
                var sym = semanticModel.GetSymbolInfo(retId, cancellationToken).Symbol;
                if (SymbolEqualityComparer.Default.Equals(sym, localSymbol))
                {
                    return true;
                }
            }

            // Guaranteed `try { ... } finally { scope.Dispose(); }` (or `scope?.Dispose();`)
            if (stmt is TryStatementSyntax tryStmt && tryStmt.Finally is not null)
            {
                foreach (var finallyStmt in tryStmt.Finally.Block.Statements)
                {
                    if (IsGuaranteedDisposalOrReturn(finallyStmt, localSymbol, auditScopeType, semanticModel, cancellationToken))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsDisposeInvocationOnLocal(
            ExpressionSyntax expression,
            ILocalSymbol localSymbol,
            INamedTypeSymbol auditScopeType,
            SemanticModel semanticModel,
            System.Threading.CancellationToken cancellationToken)
        {
            if (expression is InvocationExpressionSyntax inv &&
                inv.Expression is MemberAccessExpressionSyntax memberAccess &&
                memberAccess.Name.Identifier.ValueText == "Dispose" &&
                memberAccess.Expression is IdentifierNameSyntax receiverId)
            {
                var receiverSym = semanticModel.GetSymbolInfo(receiverId, cancellationToken).Symbol;
                if (SymbolEqualityComparer.Default.Equals(receiverSym, localSymbol))
                {
                    var disposeSym = semanticModel.GetSymbolInfo(inv, cancellationToken).Symbol as IMethodSymbol;
                    if (disposeSym is null || SymbolEqualityComparer.Default.Equals(disposeSym.ContainingType, auditScopeType))
                    {
                        return true;
                    }
                }
            }

            if (expression is ConditionalAccessExpressionSyntax condAccess &&
                condAccess.Expression is IdentifierNameSyntax condReceiverId &&
                condAccess.WhenNotNull is InvocationExpressionSyntax condInv &&
                condInv.Expression is MemberBindingExpressionSyntax memberBinding &&
                memberBinding.Name.Identifier.ValueText == "Dispose")
            {
                var receiverSym = semanticModel.GetSymbolInfo(condReceiverId, cancellationToken).Symbol;
                if (SymbolEqualityComparer.Default.Equals(receiverSym, localSymbol))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
