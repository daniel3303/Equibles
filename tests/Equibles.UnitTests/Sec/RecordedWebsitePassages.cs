namespace Equibles.UnitTests.Sec;

// Website passages recorded verbatim from public SEC filings.
internal static class RecordedWebsitePassages
{
    // A trust's 10-K, filed 2026-02-25.
    public const string TrustAnnualReport =
        "The Trust creates and redeems Shares from time to time but only in Baskets. A Basket equals a block of 10,000 Shares. See “—Description of Creation and Redemption of Shares.” The Sponsor will determine the Trust’s NAV on each business day as of 4:00 p.m., New York time, or as soon thereafter as practicable. The Sponsor will also determine the NAV per Share, which equals the NAV divided by the number of outstanding Shares. Each business day, the Sponsor will publish the Trust’s NAV and NAV per Share on the Trust’s website, etfs.grayscale.com/gbtc, as soon as practicable after the Trust’s NAV and NAV per Share have been determined by the Sponsor. See “—Valuation of Bitcoin and Determination of NAV.”";

    // Another trust's 10-K, filed 2026-02-25: the end of one stored chunk, cut inside the
    // address, and the start of the next, which the chunker began before that end.
    public const string TrustAnnualReportChunkCutInTheAddress =
        "The Trust creates and redeems Shares from time to time but only in Baskets. A Basket equals a block of 10,000 Shares. See “—Description of Creation and Redemption of Shares.” The Sponsor will determine the Trust’s NAV on each business day as of 4:00 p.m., New York time, or as soon thereafter as practicable. The Sponsor will also determine the NAV per Share, which equals the NAV divided by the number of outstanding Shares. Each business day, the Sponsor will publish the Trust’s NAV and NAV per Share on the Trust’s website, etfs.grayscale.";

    public const string TrustAnnualReportNextChunk =
        "from time to time but only in Baskets. A Basket equals a block of 10,000 Shares. See “—Description of Creation and Redemption of Shares.” The Sponsor will determine the Trust’s NAV on each business day as of 4:00 p.m., New York time, or as soon thereafter as practicable. The Sponsor will also determine the NAV per Share, which equals the NAV divided by the number of outstanding Shares. Each business day, the Sponsor will publish the Trust’s NAV and NAV per Share on the Trust’s website, etfs.grayscale.com/eth, as soon as practicable after the Trust’s NAV and NAV per Share have been determined by the Sponsor. See “—Valuation of Ether and Determination of NAV.”";

    // The first trust's DEF 14A, filed 2024-02-23.
    public const string TrustProxy =
        "You can also view these consent materials on the internet at our website at www.proxyvote.com. You may also obtain other information about us by visiting our website at www.etfs.grayscale.com/gbtc. Other than the Consent Solicitation Statement, information contained on our website is not part of this Consent Solicitation Statement.";

    // An operating company's DEF 14A, filed 2022-12-19.
    public const string CompanyProxy =
        "copy of our Annual Report on Form 10-K for the year ended December 31, 2021 (the “2021 Form 10-K”), is enclosed\n"
        + "with this Proxy Statement and is available on our website *(http://www. Proxyvote.com/AIXN*). We will provide copies of the exhibits\n"
        + "to the 2021 Form 10-K upon payment of a nominal fee to cover the reasonable expenses of providing those exhibits.";

    // A delisted company's 10-K, filed 2025-03-31: two of its chunks.
    public const string DelistedSalesChannels =
        "These PERS technologies, as well as other personal safety devices are sold direct-to-consumer through the Company’s eCommerce website and Amazon.com, through dealers and resellers, as well as directly to the United States Veterans Health Administration (“VHA”).";

    public const string DelistedWebsiteAddress =
        "Our website address is www.logicmark.com. The information contained therein or connected thereto shall not be deemed to be a part of or incorporated into this Report.";

    // The retailer's own 10-K, filed 2026-02-06.
    public const string RetailerAnnualReport =
        "Our investor relations website is amazon.com/ir and we encourage investors to use it as a way of easily finding information about us. We promptly make available on this website, free of charge, the reports that we file or furnish with the Securities and Exchange Commission (“SEC”), corporate governance information (including our Code of Business Conduct and Ethics), and select press releases.";
}
