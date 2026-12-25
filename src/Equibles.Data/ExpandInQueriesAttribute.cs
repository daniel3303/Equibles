namespace Equibles.Data;

/// <summary>
/// Marks a static method queries may call: <see cref="QueryMethodExpander"/> puts the named static expression property in
/// the call's place before translation, so one rule serves loaded entities and SQL alike.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ExpandInQueriesAttribute(string expressionProperty) : Attribute
{
    public string ExpressionProperty { get; } = expressionProperty;
}
