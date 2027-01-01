### Fixed

- Mark a weekly or monthly `GetStockPrices` bar as partial while the price of its last weekday is not stored yet, for up
  to three days after it. The bar previously showed an earlier close as the final one of the week or month.
