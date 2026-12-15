namespace Equibles.Integrations.Wikidata.Models;

/// <summary>
/// One result row; property names mirror the variable names selected by the
/// query (<c>?key ?website ?language</c>, where the key is the CIK or LEI the query joined on
/// and the language qualifies the website's statement, absent when it has none).
/// </summary>
public class SparqlBinding
{
    public SparqlValue Key { get; set; }
    public SparqlValue Website { get; set; }
    public SparqlValue Language { get; set; }
}
