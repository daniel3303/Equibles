using System.Globalization;
using Equibles.Sec.Data.Models;

namespace Equibles.Sec.BusinessLogic;

/// <summary>One FILER block of a submission header: the filer's CIK and the file number it files under.</summary>
public sealed record SecSubmissionFiler(string Cik, string FileNumber);

/// <summary>
/// The filers and filing date a submission's SEC-HEADER states. Reads both layouts EDGAR serves: the
/// tagged <c>.hdr.sgml</c> (<c>&lt;CIK&gt;</c>, <c>&lt;FILE-NUMBER&gt;</c>) and the header of a full
/// <c>.txt</c> submission (<c>CENTRAL INDEX KEY:</c>, <c>SEC FILE NUMBER:</c>). Blocks other than
/// FILER (a subject company, a reporting owner) are never read as a filer; <see cref="Parties"/>
/// lists every block under its own role.
/// </summary>
public sealed class SecSubmissionFilers
{
    private static readonly (string Tag, string Label, SecSubmissionPartyRole Role)[] Blocks =
    [
        ("<FILER>", "FILER:", SecSubmissionPartyRole.Filer),
        ("<SUBJECT-COMPANY>", "SUBJECT COMPANY:", SecSubmissionPartyRole.SubjectCompany),
        ("<FILED-BY>", "FILED BY:", SecSubmissionPartyRole.FiledBy),
        ("<REPORTING-OWNER>", "REPORTING-OWNER:", SecSubmissionPartyRole.ReportingOwner),
        ("<ISSUER>", "ISSUER:", SecSubmissionPartyRole.Issuer),
    ];

    public IReadOnlyList<SecSubmissionFiler> Filers { get; }

    /// <summary>Every block that names a CIK, in header order. Only a FILER block is also in <see cref="Filers"/>.</summary>
    public IReadOnlyList<SecSubmissionPartyEvidence> Parties { get; }

    /// <summary>The FILING-DATE (FILED AS OF DATE) the header states, or null when absent.</summary>
    public DateOnly? FilingDate { get; }

    private SecSubmissionFilers(
        IReadOnlyList<SecSubmissionFiler> filers,
        IReadOnlyList<SecSubmissionPartyEvidence> parties,
        DateOnly? filingDate
    )
    {
        Filers = filers;
        Parties = parties;
        FilingDate = filingDate;
    }

    /// <summary>Reads the header of <paramref name="submission"/>; an empty result when it has none.</summary>
    public static SecSubmissionFilers Parse(string submission)
    {
        var filers = new List<SecSubmissionFiler>();
        var parties = new List<SecSubmissionPartyEvidence>();
        DateOnly? filingDate = null;
        if (string.IsNullOrEmpty(submission))
            return new SecSubmissionFilers(filers, parties, null);

        var header = HeaderOf(submission);
        string cik = null;
        string fileNumber = null;
        string name = null;
        SecSubmissionPartyRole? role = null;
        var blockOrdinal = -1;

        void Close()
        {
            if (role == SecSubmissionPartyRole.Filer && cik != null)
                filers.Add(new SecSubmissionFiler(cik, fileNumber));
            if (role is { } stated && Canonical(cik) is { Length: <= 10 } canonical)
                parties.Add(new(stated, canonical, blockOrdinal, name, fileNumber));
            role = null;
            cik = null;
            fileNumber = null;
            name = null;
        }

        foreach (
            var line in header
                .Split('\n')
                .Select(rawLine => rawLine.Trim())
                .Where(line => line.Length > 0)
        )
        {
            var opened = Array.FindIndex(
                Blocks,
                block =>
                    line.Equals(block.Tag, StringComparison.OrdinalIgnoreCase)
                    || line.Equals(block.Label, StringComparison.OrdinalIgnoreCase)
            );
            if (opened >= 0)
            {
                Close();
                role = Blocks[opened].Role;
                blockOrdinal++;
                continue;
            }

            if (
                Blocks.Any(block =>
                    line.Equals($"</{block.Tag[1..]}", StringComparison.OrdinalIgnoreCase)
                )
            )
            {
                Close();
                continue;
            }

            if (
                filingDate == null
                && (ValueAfter(line, "<FILING-DATE>") ?? ValueAfter(line, "FILED AS OF DATE:"))
                    is { } stated
                && DateOnly.TryParseExact(
                    stated,
                    "yyyyMMdd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var parsed
                )
            )
            {
                filingDate = parsed;
                continue;
            }

            if (role == null)
                continue;

            if ((ValueAfter(line, "<CIK>") ?? ValueAfter(line, "CENTRAL INDEX KEY:")) is { } c)
                cik ??= c;
            else if (
                (ValueAfter(line, "<FILE-NUMBER>") ?? ValueAfter(line, "SEC FILE NUMBER:")) is { } f
            )
                fileNumber ??= f;
            else if (
                (
                    ValueAfter(line, "<CONFORMED-NAME>")
                    ?? ValueAfter(line, "COMPANY CONFORMED NAME:")
                ) is
                { } n
            )
                name ??= n;
        }

        Close();
        return new SecSubmissionFilers(filers, parties, filingDate);
    }

    /// <summary>
    /// The file number of the filer whose CIK is <paramref name="cik"/>, compared without padding;
    /// null when no FILER block names that CIK.
    /// </summary>
    public string FileNumberOf(string cik)
    {
        var wanted = Canonical(cik);
        return wanted == null
            ? null
            : Filers.FirstOrDefault(filer => Canonical(filer.Cik) == wanted)?.FileNumber;
    }

    /// <summary>
    /// True when a FILER block names <paramref name="cik"/>, compared without padding; a subject
    /// company, reporting owner or issuer block never counts.
    /// </summary>
    public bool ListsFiler(string cik)
    {
        var wanted = Canonical(cik);
        return wanted != null && Filers.Any(filer => Canonical(filer.Cik) == wanted);
    }

    // Only the header is read, so a quoted tag in a document body never counts.
    public static string HeaderOf(string submission)
    {
        var end = submission.IndexOf("</SEC-HEADER>", StringComparison.OrdinalIgnoreCase);
        if (end < 0)
            end = submission.IndexOf("<DOCUMENT>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? submission : submission[..end];
    }

    private static string ValueAfter(string line, string label)
    {
        if (!line.StartsWith(label, StringComparison.OrdinalIgnoreCase))
            return null;
        var value = line[label.Length..].Trim();
        return value.Length == 0 ? null : value;
    }

    private static string Canonical(string cik)
    {
        var trimmed = cik?.Trim().TrimStart('0');
        return string.IsNullOrEmpty(trimmed) || !trimmed.All(char.IsAsciiDigit) ? null : trimmed;
    }
}
