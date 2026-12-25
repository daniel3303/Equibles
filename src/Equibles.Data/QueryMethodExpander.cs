using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Equibles.Data;

/// <summary>
/// Replaces every call to an <see cref="ExpandInQueriesAttribute"/> method on a row of a query by the expression it names. SQL
/// cannot hold a choice between two entities, so whatever the query reads from the chosen entity is read inside each
/// branch: <c>(test ? a : b).Ticker</c> becomes <c>test ? a.Ticker : b.Ticker</c>.
/// </summary>
public sealed class QueryMethodExpander : IQueryExpressionInterceptor
{
    public static readonly QueryMethodExpander Instance = new();

    private static readonly ConcurrentDictionary<MethodInfo, LambdaExpression> Expansions = new();

    private QueryMethodExpander() { }

    public Expression QueryCompilationStarting(
        Expression queryExpression,
        QueryExpressionEventData eventData
    ) => new Rewriter().Visit(queryExpression);

    private static LambdaExpression ExpansionOf(MethodInfo method) =>
        Expansions.GetOrAdd(
            method,
            static called =>
                called.GetCustomAttribute<ExpandInQueriesAttribute>() is { } attribute
                    ? (LambdaExpression)
                        called
                            .DeclaringType.GetProperty(attribute.ExpressionProperty)
                            .GetValue(null)
                    : null
        );

    private sealed class Rewriter : ExpressionVisitor
    {
        // The choices this rewrite made; a conditional the query wrote itself keeps its shape.
        private readonly HashSet<Expression> _choices = [];

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (ReadsRow(node) && ExpansionOf(node.Method) is { } expansion)
                return Mark(
                    new ParameterReplacer(expansion.Parameters[0], Visit(node.Arguments[0])).Visit(
                        expansion.Body
                    )
                );
            var instance = Visit(node.Object);
            var arguments = Visit(node.Arguments);
            return arguments.Count > 0 && instance == null && IsChoice(arguments[0])
                ? PushInto(
                    arguments[0],
                    branch => Expression.Call(node.Method, [branch, .. arguments.Skip(1)])
                )
                : node.Update(instance, arguments);
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            var source = Visit(node.Expression);
            return IsChoice(source)
                ? PushInto(source, branch => Expression.MakeMemberAccess(branch, node.Member))
                : node.Update(source);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            var left = Visit(node.Left);
            var right = Visit(node.Right);
            if (IsChoice(left))
                return PushInto(left, branch => node.Update(branch, node.Conversion, right));
            return IsChoice(right)
                ? PushInto(right, branch => node.Update(left, node.Conversion, branch))
                : node.Update(left, node.Conversion, right);
        }

        // A call on an entity the caller holds, not a row of the query, is an ordinary value: it stays a call, evaluated once
        // before the query runs.
        private static bool ReadsRow(MethodCallExpression call)
        {
            if (call.Arguments.Count == 0 || call.Object != null)
                return false;
            var finder = new ParameterFinder();
            finder.Visit(call.Arguments[0]);
            return finder.Found;
        }

        private bool IsChoice(Expression expression) =>
            expression != null && _choices.Contains(expression);

        private Expression PushInto(Expression choice, Func<Expression, Expression> read)
        {
            var conditional = (ConditionalExpression)choice;
            return Mark(
                Expression.Condition(
                    conditional.Test,
                    read(conditional.IfTrue),
                    read(conditional.IfFalse)
                )
            );
        }

        // SQL holds a choice between two strings or two numbers as it is.
        private Expression Mark(Expression expression)
        {
            if (
                expression is ConditionalExpression { Type: { IsValueType: false } type }
                && type != typeof(string)
            )
                _choices.Add(expression);
            return expression;
        }
    }

    private sealed class ParameterFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found = true;
            return node;
        }
    }

    private sealed class ParameterReplacer(ParameterExpression parameter, Expression replacement)
        : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? replacement : base.VisitParameter(node);
    }
}
