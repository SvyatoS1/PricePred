Test set: 9342 product-months (temporal split at 70% of calendar months), 10 independent runs, mean ± sample std.

| Model | Features | MAE ↓ | RMSE ↓ | R² ↑ | MAPE % ↓ (demand>0) | At corridor edge % |
|---|:-:|---:|---:|---:|---:|---:|
| RF A - 5 features | 5 | 2.370 ± 0.008 | 4.515 ± 0.026 | 0.285 ± 0.008 | 74.6 ± 0.8 | 87.6 ± 1.5 |
| RF B - 7 features | 7 | 2.309 ± 0.005 | 4.469 ± 0.016 | 0.300 ± 0.005 | 74.0 ± 0.3 | 94.3 ± 0.8 |
| RF C - 7 features + monotonic | 7 | 2.302 ± 0.004 | 4.469 ± 0.016 | 0.300 ± 0.005 | 73.0 ± 0.3 | 97.1 ± 0.3 |
| Gradient boosting | 7 | 2.395 ± 0.016 | 4.727 ± 0.047 | 0.217 ± 0.016 | 75.2 ± 0.7 | 82.4 ± 2.2 |
| Linear regression | 7 | 2.307 ± 0.003 | 4.470 ± 0.005 | 0.299 ± 0.002 | 77.5 ± 0.1 | 75.7 ± 1.9 |
| Naive: last month | - | 2.388 ± 0.000 | 4.791 ± 0.000 | 0.195 ± 0.000 | 92.4 ± 0.0 | n/a |
| Naive: 3-month mean | - | 2.346 ± 0.000 | 4.687 ± 0.000 | 0.230 ± 0.000 | 81.6 ± 0.0 | n/a |

| Paired difference (first − second) | ΔMAE | ΔRMSE | ΔR² | wins (lower MAE) |
|---|---:|---:|---:|---:|
| B − A: 7 features vs 5 features | -0.061 ± 0.008 | -0.046 ± 0.017 | 0.014 ± 0.005 | 10/10 |
| C − B: monotonic constraints vs none | -0.007 ± 0.003 | 0.000 ± 0.005 | -0.000 ± 0.002 | 10/10 |
| C − GB: production RF vs gradient boosting | -0.094 ± 0.018 | -0.258 ± 0.050 | 0.083 ± 0.017 | 10/10 |
| C − NAIVE_MEAN3: production RF vs 3-month-mean naive | -0.044 ± 0.004 | -0.218 ± 0.016 | 0.070 ± 0.005 | 10/10 |
