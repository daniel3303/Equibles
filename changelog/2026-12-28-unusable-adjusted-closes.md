### Fixed

- Stop showing an adjusted close where the stored adjustment gives no valid price. `GetStockPrices` prints a dash there and in every earlier session it spoils, in daily, weekly and monthly rows, and says so. Prices and volume are unchanged.
