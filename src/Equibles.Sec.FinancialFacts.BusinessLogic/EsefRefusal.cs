namespace Equibles.Sec.FinancialFacts.BusinessLogic;

/// <summary>
/// Why a European report is refused before any figure is read: a stable rule name and, where one is at fault, the
/// namespace prefix. The refusal is a property of the report under this parser, so reading it again changes nothing.
/// </summary>
public sealed record EsefRefusal(string Rule, string Reason, string Prefix = null)
{
    private const string Mark = "esef-refusal";
    private const string ReboundRule = "rebound-prefix";
    private const string ReservedRule = "reserved-prefix";
    private const int MaximumPrefixLength = 64;

    public string Message =>
        Prefix == null
            ? $"European report refused ({Rule}): {Reason}."
            : $"European report refused ({Rule}, prefix '{Shown(Prefix)}'): {Reason}.";

    /// <summary>Whether two prefixes that differ only by letter case can be what the rule tripped on.</summary>
    internal bool MayBeCaseOnly => Rule is ReboundRule or ReservedRule;

    /// <summary>The refusal as the exception callers already catch for unreadable report content.</summary>
    public InvalidDataException ToException() => new(Message) { Data = { [Mark] = true } };

    public static bool IsRefusal(Exception exception) =>
        exception is InvalidDataException && exception.Data.Contains(Mark);

    public static EsefRefusal Empty() => new("empty-report", "it has no content");

    public static EsefRefusal NotXml(string detail) =>
        new("not-xml", $"it is not well-formed XML, {detail.TrimEnd('.')}");

    public static EsefRefusal WrongRoot() =>
        new("wrong-root", "its root element is not an XHTML html element");

    public static EsefRefusal MissingBinding(string prefix) =>
        new("missing-binding", "the namespace it stands for is never declared", prefix);

    public static EsefRefusal ReboundPrefix(string prefix) =>
        new(ReboundRule, "the prefix is bound to two namespaces", prefix);

    public static EsefRefusal ReservedPrefix(string prefix) =>
        new(ReservedRule, "a reserved XBRL prefix is bound to another namespace", prefix);

    public static EsefRefusal AmbiguousStandard(string prefix) =>
        new(
            "ambiguous-standard-prefix",
            "it is spelled in more than one way and not exactly one of them is that vocabulary",
            prefix
        );

    public static EsefRefusal TooManyPrefixes() =>
        new(
            "too-many-prefixes",
            "telling its prefixes apart takes more work than a report can need"
        );

    public static EsefRefusal UndeclaredPrefix(string prefix) =>
        new("undeclared-prefix", "a tagged name uses a prefix that is not declared", prefix);

    public static EsefRefusal InvalidName() =>
        new("invalid-name", "a tagged name is not a valid qualified name");

    public static EsefRefusal UnprefixedName() =>
        new("unprefixed-name", "a tagged name has no prefix the shared parser can read");

    public static EsefRefusal AliasedElement(string prefix) =>
        new("aliased-element", "an XBRL element is written under an unexpected prefix", prefix);

    public static EsefRefusal UnsupportedUnit(string prefix = null) =>
        new("unsupported-unit", "a unit measure has no unambiguous identity", prefix);

    private static string Shown(string prefix) =>
        prefix.Length <= MaximumPrefixLength ? prefix : prefix[..MaximumPrefixLength];
}
