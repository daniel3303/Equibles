### Fixed

- Keep reading new filings while EDGAR fails a departed filer's request. A filing or an image that EDGAR answered with a 502 or 504 is retried with doubling waits, over eight minutes for eight failures, and the filing scraper read no new filing until they ended. During those waits the document scraper now polls the latest-filings feed at `DocumentScraper:RecentFeedPollSeconds` and reads the filings it flags. The failing request keeps its attempts and waits, and rate-limit pauses, archive slices and every other request behave as before.
