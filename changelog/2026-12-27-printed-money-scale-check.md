### Added

- The worker now records whether the units a European report prints, such as "DKK million", agree with the scale of its
  money tags. It keeps counts and examples of disagreements even when most figures agree. It reads stored reports only
  and changes no figure. Set `PrintedMoneyScaleCheck__Enabled=false` to turn it off.
