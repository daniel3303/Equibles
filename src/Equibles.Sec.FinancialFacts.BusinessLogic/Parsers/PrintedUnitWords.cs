namespace Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;

/// <summary>
/// The words one language prints a table's unit in, spelled without spaces as <see cref="PrintedMoneyUnitReader"/>
/// compares them. A word this list lacks leaves its report without a verdict; it never makes one.
/// </summary>
internal sealed record PrintedUnitWords(
    string Language,
    string[] Thousand,
    string[] Million,
    string[] Billion,
    string[] In,
    string[] Of,
    string[] Whole,
    string[] PerShare
)
{
    public static readonly IReadOnlyList<PrintedUnitWords> All =
    [
        new(
            "en",
            ["thousand", "thousands"],
            ["million", "millions", "mn", "mln"],
            ["billion", "billions", "bn"],
            ["in"],
            ["of"],
            ["whole", "full"],
            ["pershare", "/share", "eps"]
        ),
        new(
            "de",
            ["tausend", "tsd"],
            ["million", "millionen", "mio"],
            ["milliarden", "mrd"],
            ["in"],
            ["von"],
            ["vollen", "ganzen"],
            ["jeaktie", "proaktie", "/aktie"]
        ),
        new(
            "fr",
            ["millier", "milliers"],
            ["million", "millions"],
            ["milliard", "milliards", "md", "mds"],
            ["en"],
            ["de", "d'"],
            ["unités"],
            ["paraction", "/action"]
        ),
        new(
            "it",
            ["migliaia", "mgl"],
            ["milione", "milioni", "mln"],
            ["miliardi", "mld"],
            ["in"],
            ["di"],
            ["unità"],
            ["perazione", "/azione"]
        ),
        new(
            "es",
            ["miles"],
            ["millón", "millones"],
            ["milesdemillones"],
            ["en"],
            ["de"],
            ["unidades"],
            ["poracción", "/acción"]
        ),
        new(
            "pt",
            ["milhares"],
            ["milhões"],
            ["milmilhões"],
            ["em"],
            ["de"],
            ["unidades"],
            ["poração", "/ação"]
        ),
        new(
            "nl",
            ["duizend", "duizenden"],
            ["miljoen", "miljoenen", "mln"],
            ["miljard", "miljarden", "mld"],
            ["in"],
            ["van"],
            ["hele"],
            ["peraandeel", "/aandeel"]
        ),
        new(
            "da",
            ["tusind", "tusinde"],
            ["million", "millioner", "mio"],
            ["milliard", "milliarder", "mia"],
            ["i"],
            ["af"],
            ["hele"],
            ["pr.aktie", "peraktie", "praktie"]
        ),
        new(
            "sv",
            ["tusen", "tusental"],
            ["miljon", "miljoner", "milj"],
            ["miljard", "miljarder", "mdr"],
            ["i"],
            ["av"],
            ["hela"],
            ["peraktie", "/aktie"]
        ),
        new(
            "nb",
            ["tusen"],
            ["million", "millioner", "mill"],
            ["milliard", "milliarder", "mrd"],
            ["i"],
            ["av"],
            ["hele"],
            ["pr.aksje", "peraksje"]
        ),
        new(
            "fi",
            ["tuhat", "tuhatta", "tuhansina"],
            ["miljoona", "miljoonaa", "miljoonina", "milj"],
            ["miljardi", "miljardia", "mrd"],
            [],
            [],
            [],
            ["osakekohtainen", "osaketta", "/osake"]
        ),
        new(
            "pl",
            ["tysiąc", "tysiące", "tysięcy", "tysiącach", "tys"],
            ["milion", "miliony", "milionów", "milionach", "mln"],
            ["miliard", "miliardy", "miliardów", "miliardach", "mld"],
            ["w"],
            [],
            ["pełnych"],
            ["naakcję", "na1akcję", "najednąakcję", "/akcję"]
        ),
    ];
}
