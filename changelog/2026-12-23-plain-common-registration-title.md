### Fixed

- A security registered with the SEC under the one word "Common" is now read as common shares instead of an unnamed kind. The word must be the whole title, in any case; "Common Units", "Class A Common" and every longer title read as before. The next company sync re-stamps the stored securities. A Schedule 13D or 13G without a usable CUSIP can then be matched to such a company, and an empty dividend answer tells a company that files no common dividend from a gap in the data.
