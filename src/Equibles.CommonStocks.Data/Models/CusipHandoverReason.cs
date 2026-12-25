using System.ComponentModel.DataAnnotations;

namespace Equibles.CommonStocks.Data.Models;

/// <summary>Why a CUSIP handover was proven, refused or left undecided.</summary>
public enum CusipHandoverReason
{
    [Display(Name = "Traded under both symbols")]
    SameNumber = 1,

    [Display(Name = "Recorded as the company's own number")]
    OwnRecord = 2,

    [Display(Name = "Stated on the company's cover pages")]
    CoverPages = 3,

    [Display(Name = "Successor registration")]
    SuccessionNotice = 4,

    [Display(Name = "Named by ownership filings")]
    OwnershipFilings = 5,

    [Display(Name = "The old number is not a common share")]
    OldNotCommon = 10,

    [Display(Name = "The main security is not a common share")]
    MainNotCommon = 11,

    [Display(Name = "Both symbols are registered on one cover page")]
    SameCoverPage = 12,

    [Display(Name = "The main share descends from a sibling class")]
    SiblingIsMain = 13,

    [Display(Name = "Both numbers traded side by side")]
    TradedTogether = 14,

    [Display(Name = "The symbol passed to another issuer")]
    SymbolPassedOn = 15,

    [Display(Name = "Another registrant states the symbol")]
    OtherRegistrant = 16,

    [Display(Name = "Ownership filings name another company")]
    OwnershipFilersNameOther = 17,

    [Display(Name = "Bankruptcy before the new number")]
    Bankruptcy = 18,

    [Display(Name = "Two predecessors end together")]
    TwoPredecessors = 19,

    [Display(Name = "Proven for two companies")]
    TwoClaimants = 20,

    [Display(Name = "The earlier registrant is still listed")]
    PredecessorStillListed = 21,

    [Display(Name = "An earlier verdict gives the number to another security")]
    AnotherSecurity = 22,

    [Display(Name = "The archive never states the number under the symbol")]
    NoArchiveSpan = 30,

    [Display(Name = "Titles and filers disagree on the class")]
    KindDisputed = 31,

    [Display(Name = "The class is unread")]
    ClassUnread = 32,

    [Display(Name = "Another number follows on the symbol, unclaimed")]
    FollowerUnclaimed = 33,

    [Display(Name = "Nothing ties the number to the company")]
    NoProof = 34,

    [Display(Name = "The numbers lead through more than one rename")]
    ChainLeavesLine = 35,

    [Display(Name = "No handover to the main symbol")]
    NoHandover = 36,

    [Display(Name = "The list of 8-K items is unread")]
    BankruptcyUnread = 37,

    [Display(Name = "A depositary share against a share")]
    AdsAgainstShare = 38,

    [Display(Name = "The share classes differ")]
    ClassDiffers = 39,

    [Display(Name = "Several common classes traded")]
    SeveralCommonClasses = 40,

    [Display(Name = "The cover page that would name the symbol is unread")]
    CoverPageUnread = 41,

    [Display(Name = "The earlier registrant is unknown")]
    PredecessorUnknown = 42,

    [Display(Name = "The earlier registrant did not leave the market")]
    PredecessorNotEnded = 43,

    [Display(Name = "The number it leads to is another security's")]
    SuccessorMoved = 44,

    [Display(Name = "The chain of numbers does not settle")]
    ChainUnsettled = 45,

    [Display(Name = "The search for ownership filings is not read whole")]
    SubjectUnread = 46,

    [Display(Name = "Only a text search names the company")]
    SubjectUnverified = 47,

    [Display(Name = "The holders are unread")]
    ContinuityUnread = 48,

    [Display(Name = "The holders do not continue")]
    HoldersDoNotContinue = 49,

    [Display(Name = "The holders do not tie the two registrants")]
    SuccessorUnlinked = 50,

    [Display(Name = "The ratio between the holders' quantities is unexplained")]
    RatioUnexplained = 51,

    [Display(Name = "Holders report the old number long after the change")]
    LateUse = 52,

    [Display(Name = "Both numbers are held side by side")]
    HeldTogether = 53,

    [Display(Name = "A bankruptcy earlier in the number's life")]
    BankruptcyOlder = 54,

    [Display(Name = "No filing says whether the share was cancelled")]
    NoInsolvencySource = 55,
}
