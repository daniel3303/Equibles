### Fixed

- Leave out the technical indicator values that read a day without a published open, high and low, such as ATR, Stochastic, ADX, pivot points and Chaikin Money Flow, instead of computing them on a price of 0. A smoothed indicator starts again after that day once its warm-up fits, and a note under the table says which indicators leave values out.
