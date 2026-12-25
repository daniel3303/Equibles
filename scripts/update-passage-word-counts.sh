#!/usr/bin/env bash
# Counts in how many of 50,000 random passages each word stands; a search inside one filing weighs its words by it.
# Run it again when the stored passages have grown by half, or when the keyword index splits words in another way.
#   $1          the file to write, for a host that ships a list of its own; without it, the list of this library
#   READ_SQL    answers the SELECT on its standard input as CSV with a header, from the database that holds the passages
#   SPLIT_PSQL  psql on a scratch database with the pg_search extension, whose word splitting is counted
#   WHICH       an SQL condition on the passages p to count, for a database with kinds of documents of its own
#   SAMPLE      how many passages to count instead of 50,000, at least 15,000: fewer repeat too few words to list any
set -euo pipefail
counts="${1:-$(dirname "$0")/../src/Equibles.Sec.BusinessLogic/Search/passage_word_counts.dat}"
read -ra from <<<"${READ_SQL:?}"
read -ra split <<<"${SPLIT_PSQL:?}"
sample="${SAMPLE:-50000}"
# The list names the words in at least seven of 50,000 passages: a larger sample makes it more exact, not longer.
least=$((sample * 7 / 50000))
split() { "${split[@]}" -X -q -A -t -v ON_ERROR_STOP=1 "$@"; }

split -c 'DROP TABLE IF EXISTS passage_sample' -c 'CREATE UNLOGGED TABLE passage_sample (id uuid, content text)'
trap 'split -c "DROP TABLE IF EXISTS passage_sample"' EXIT
# Of how many passages the sample was drawn, which tells when to count again; unknown for a part of them.
of=""
if [[ -z "${WHICH:-}" ]]; then
    stored="$("${from[@]}" <<<"SELECT reltuples::bigint AS n FROM pg_class WHERE oid = '\"Chunk\"'::regclass" | tail -n 1)"
    of=", of about $stored stored passages"
fi
# A thousand passages a query and five seconds between two queries, so the sample never weighs on the database.
while (($(split -c 'SELECT count(DISTINCT id) FROM passage_sample') < sample)); do
    "${from[@]}" <<<"SELECT p.\"Id\", p.\"Content\" FROM (SELECT gen_random_uuid() AS id FROM generate_series(1, 1000)) r
        CROSS JOIN LATERAL (SELECT * FROM \"Chunk\" c WHERE c.\"Id\" >= r.id ORDER BY c.\"Id\" LIMIT 1) p
        WHERE p.\"Content\" <> '' AND (${WHICH:-true})" |
        split -c '\copy passage_sample FROM PSTDIN (FORMAT csv, HEADER)'
    sleep 5
done

fresh="$(mktemp)"
split >"$fresh" <<SQL
CREATE TEMP TABLE passage AS SELECT DISTINCT ON (id) id, content::pdb.unicode_words::text[] AS words FROM passage_sample;
-- Spaces part the words of the list, so the rare word that holds one (before a combining mark) stays out of it.
CREATE TEMP TABLE word AS
    SELECT word, count(*) AS n FROM (SELECT DISTINCT id, unnest(words) AS word FROM passage) w
    WHERE word !~ '[[:space:]]' GROUP BY word;
SELECT 'passages ' || count(*) || E'\nwords ' || round(avg(cardinality(words)), 1) FROM passage;
-- What a word outside the list counts for: the mean weight of such words, each as often as it stands in a passage.
SELECT 'unlisted ' || round((sum(n * ln(1 + (p.all - n + 0.5) / (n + 0.5))) / sum(n))::numeric, 1)
    FROM word, (SELECT count(*) AS all FROM passage) p WHERE n < $least;
SELECT n || ' ' || string_agg(word, ' ' ORDER BY word COLLATE "C") FROM word WHERE n >= $least GROUP BY n ORDER BY n DESC;
SQL
{
    echo "// Counted on $(date -u +%F) by scripts/update-passage-word-counts.sh$of"
    cat "$fresh"
} >"$counts"
rm -f "$fresh"
