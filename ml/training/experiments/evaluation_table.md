Test set: 9342 product-months (temporal split at 70% of calendar months), 10 independent runs, mean ± sample std.

| Model | Features | MAE ↓ | RMSE ↓ | R² ↑ | MAPE % ↓ (demand>0) | Edge % if its price response chose the price |
|---|:-:|---:|---:|---:|---:|---:|
| RF A - 5 features | 5 | 2.370 ± 0.008 | 4.515 ± 0.026 | 0.285 ± 0.008 | 74.6 ± 0.8 | 87.6 ± 1.5 |
| RF B - 7 features | 7 | 2.309 ± 0.005 | 4.469 ± 0.016 | 0.300 ± 0.005 | 74.0 ± 0.3 | 94.3 ± 0.8 |
| RF C - 7 features + monotonic | 7 | 2.302 ± 0.004 | 4.469 ± 0.016 | 0.300 ± 0.005 | 73.0 ± 0.3 | 97.1 ± 0.3 |
| RF D - 13 features + monotonic (production) | 13 | 2.185 ± 0.005 | 4.277 ± 0.012 | 0.359 ± 0.004 | 68.0 ± 0.2 | 98.4 ± 0.4 |
| Gradient boosting | 7 | 2.395 ± 0.016 | 4.727 ± 0.047 | 0.217 ± 0.016 | 75.2 ± 0.7 | 82.4 ± 2.2 |
| Gradient boosting | 13 | 2.262 ± 0.010 | 4.535 ± 0.037 | 0.279 ± 0.012 | 69.1 ± 0.4 | 87.7 ± 1.1 |
| Linear regression | 7 | 2.307 ± 0.003 | 4.470 ± 0.005 | 0.299 ± 0.002 | 77.5 ± 0.1 | 75.7 ± 1.9 |
| Linear regression | 13 | 2.188 ± 0.002 | 4.324 ± 0.006 | 0.345 ± 0.002 | 76.8 ± 0.1 | 80.6 ± 1.4 |
| Naive: last month | - | 2.388 ± 0.000 | 4.791 ± 0.000 | 0.195 ± 0.000 | 92.4 ± 0.0 | n/a |
| Naive: 3-month mean | - | 2.346 ± 0.000 | 4.687 ± 0.000 | 0.230 ± 0.000 | 81.6 ± 0.0 | n/a |

Production no longer lets the forest choose the price, so the last column is not what the dashboard shows: it is the reason why.

| Paired difference (first − second) | ΔMAE | ΔRMSE | ΔR² | wins (lower MAE) |
|---|---:|---:|---:|---:|
| B − A: 7 features vs 5 features | -0.061 ± 0.008 | -0.046 ± 0.017 | 0.014 ± 0.005 | 10/10 |
| C − B: monotonic constraints vs none | -0.007 ± 0.003 | 0.000 ± 0.005 | -0.000 ± 0.002 | 10/10 |
| D − C: past sales vs none | -0.117 ± 0.004 | -0.192 ± 0.012 | 0.059 ± 0.004 | 10/10 |
| D − GB13: production RF vs gradient boosting, same inputs | -0.077 ± 0.009 | -0.258 ± 0.031 | 0.080 ± 0.010 | 10/10 |
| D − LR13: production RF vs linear regression, same inputs | -0.004 ± 0.005 | -0.047 ± 0.012 | 0.014 ± 0.004 | 8/10 |
| D − NAIVE_LAST: production RF vs last-month naive | -0.203 ± 0.005 | -0.514 ± 0.012 | 0.163 ± 0.004 | 10/10 |
| D − NAIVE_MEAN3: production RF vs 3-month-mean naive | -0.161 ± 0.005 | -0.410 ± 0.012 | 0.129 ± 0.004 | 10/10 |
