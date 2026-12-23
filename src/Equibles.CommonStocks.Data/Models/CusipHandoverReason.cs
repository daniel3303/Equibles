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
}
