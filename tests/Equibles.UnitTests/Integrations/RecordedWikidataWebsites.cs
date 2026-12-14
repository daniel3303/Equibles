namespace Equibles.UnitTests.Integrations;

// Official-website (P856) statements recorded from the Wikidata query service, each with its
// language qualifier (P407), null when it has none.
internal static class RecordedWikidataWebsites
{
    public const string EquinorCik = "0001140625";

    // Equinor (Q1776022), recorded 2026-12-14.
    public static readonly (string Website, string Language)[] Equinor =
    [
        ("https://equinorstorage.de", "http://www.wikidata.org/entity/Q188"),
        ("https://equinor.jp", "http://www.wikidata.org/entity/Q5287"),
        ("https://equinor.ar", "http://www.wikidata.org/entity/Q1321"),
        ("https://equinorcelticsea.co.uk", "http://www.wikidata.org/entity/Q1860"),
        ("https://equinor.com.br", "http://www.wikidata.org/entity/Q1321"),
        ("https://equinor.pl", "http://www.wikidata.org/entity/Q809"),
        ("https://equinor.de", "http://www.wikidata.org/entity/Q188"),
        ("https://equinor.ar/en", "http://www.wikidata.org/entity/Q1860"),
        ("https://equinor.co.kr", "http://www.wikidata.org/entity/Q9176"),
        ("https://equinor.jp/en", "http://www.wikidata.org/entity/Q1860"),
        ("https://equinor.co.kr/en", "http://www.wikidata.org/entity/Q1860"),
        ("https://equinorstorage.de/en", "http://www.wikidata.org/entity/Q1860"),
        ("https://equinor.no", "http://www.wikidata.org/entity/Q25167"),
        ("https://equinor.com", "http://www.wikidata.org/entity/Q1860"),
    ];

    // Siemens (LEI W38RGI023J3WT1HWRP32), recorded 2026-12-14: its own site in several languages.
    public static readonly (string Website, string Language)[] Siemens =
    [
        ("http://www.siemens.com.mx", null),
        ("https://www.siemens.com/", "http://www.wikidata.org/entity/Q20923490"),
    ];

    // Buzzi (LEI 5299003DX5YLKSVJ6K59), recorded 2026-12-14: its own site in Italian beside its
    // subsidiaries' unlabelled ones.
    public static readonly (string Website, string Language)[] Buzzi =
    [
        ("https://www.alamocement.com/", null),
        ("https://www.unicalcestruzzi.it/", "http://www.wikidata.org/entity/Q652"),
        ("https://www.zapa.cz/cs", null),
        ("https://www.dyckerhoff.pl/", null),
        ("https://www.dyckerhoff.com/", null),
        ("https://www.buzziunicem.it", "http://www.wikidata.org/entity/Q652"),
        ("https://www.buzziunicemusa.com/", null),
        ("https://www.cement.cz/", null),
        ("https://www.cimentonacional.com.br/", null),
        ("https://www.buzzi.com", "http://www.wikidata.org/entity/Q652"),
        ("https://www.dyckerhoff-basal.nl/", null),
        ("https://www.cimalux.lu/", null),
        ("https://www.alamoconcrete.com/", null),
    ];

    // Keihan Holdings (LEI 353800ADZSZ9AD39RL13), recorded 2026-12-14: its English entry is a
    // page of its own Japanese site.
    public static readonly (string Website, string Language)[] Keihan =
    [
        ("https://www.keihan-holdings.co.jp/", null),
        ("https://www.keihan.co.jp/travel/", "http://www.wikidata.org/entity/Q1860"),
        ("https://www.keihan.co.jp/travel/", "http://www.wikidata.org/entity/Q9176"),
        ("https://www.keihan.co.jp/travel/", "http://www.wikidata.org/entity/Q13414913"),
        ("https://www.keihan.co.jp/travel/", "http://www.wikidata.org/entity/Q18130932"),
        ("https://www.keihan.co.jp/", "http://www.wikidata.org/entity/Q5287"),
    ];
}
