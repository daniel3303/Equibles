### Fixed

- Read a European report that declares two namespace prefixes differing only by letter case, such as `ref` and `REF`. The report was refused at import and in the facts sweep, and its filer's own figures could have been attributed to the other namespace. Reports an earlier version gave up on are read once more.
- Say why a European report is refused: each refusal now names its rule and prefix instead of one sentence for every cause.
- Log one error for a European report the parser refuses, not one for each try, and leave it alone until the refusal rules change.
