### Changed

- Store a daily bar without its opening price when that price is withheld. High, low, close and volume stay as
  reported, and no other price takes the open's place. Price history shows a dash and names the sessions, and a weekly
  or monthly bar has no open when its first session has none.
- Keep indicators of the day's range, such as ATR, ADX and the stochastics, on a day without an open. Balance of power
  has no value that day.
- Read daily bars without an open from an Equibles account.
