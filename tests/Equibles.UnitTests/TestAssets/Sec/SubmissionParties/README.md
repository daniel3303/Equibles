# Submission header captures

The headers of three submissions, captured from EDGAR on 2026-12-23 in both layouts it serves. Each
`*.hdr.sgml` is `https://www.sec.gov/Archives/edgar/data/{cik}/{accession without dashes}/{accession}.hdr.sgml`
unchanged; each `*.txt` is the start of the complete submission `{accession}.txt`, up to and including
`</SEC-HEADER>`. Two name a subject company and the registrant that filed about it, and no filer; the third names two
filers.

SHA-256 as committed:

    b7e4293f63b80d6e2e53a7c4fb628842e49e93237d279a40fefd0e8eae12becd  co-registrants-0001104659-26-134614.hdr.sgml
    3f5340ba1b1d70a4ea33d950fea5d36f2961dab7a888fe441a1ba4d1fe16acbf  co-registrants-0001104659-26-134614.txt
    586b37255bf8aa261a1d94650c58ba9a25af2183868239892c70a96d9cade624  subject-and-filed-by-0000921895-26-003311.hdr.sgml
    e7cc0207ef803e658918cb38cc7fd27fd80104d9656dd927463565ed0066ef2f  subject-and-filed-by-0000921895-26-003311.txt
    b0ac6e40f7130714e1307cf90256732e0eb2c56493be800036a45cd2c15c2072  subject-with-file-number-0001193125-26-487737.hdr.sgml
    0e7ee8b6efbca6ccdcec756d12d5d1d0a133a5f5d787f22c8403030802d00e5e  subject-with-file-number-0001193125-26-487737.txt
