# Same method, two datasets: Olist and dunnhumby

Source: `dunnhumby_method_check.py`, results in `dunnhumby_method_check_results.json`. Production stays on Olist.

dunnhumby "Breakfast at the Frat" (Source Files, research and non-commercial use): 55 products in 4 grocery categories across
77 stores, 156 weeks. dunnhumby describes it as a "representation" of sales and "(nearly) real-world" data, so it must not be cited
as raw retailer data. It is grocery sold in stores, not e-commerce: it checks the method, and does not predict Olist's results.
Competitor price and stock are not in it, so the forest has fewer inputs there than on Olist.

## Forecast accuracy (test months, temporal 70/30 split, same forest settings)

Olist and dunnhumby monthly: mean of 3 seeds. dunnhumby weekly: 1 seed.

| | Olist, product-month | dunnhumby, store-product-month | dunnhumby, store-product-week |
|---|---:|---:|---:|
| Rows | 19,120 | 136,374 | 574,883 |
| Mean units per row | 2.6 | 75.5 | 17.9 |
| Rows with zero sales | 29% | 2% | 9% |
| Naive "same as last period", R² | 0.175 | 0.398 | 0.485 |
| Forest, R² | 0.360 | 0.680 | 0.706 |
| Forest + promotion flags, R² | n/a | 0.757 | 0.798 |
| Forest, WAPE | 74.0% | 38.3% | 36.9% |
| Forest + promotion flags, WAPE | n/a | 33.7% | 32.9% |
| Forest, MAE (units) | 2.183 | 27.270 | 6.365 |
| Forest, MAPE, rows with sales | 68.0% | 115.6% | 68.3% |

MAE is in units and depends on sales volume, so it cannot be compared across columns. R² is flattered where products differ a lot in
volume. WAPE and the gain over the naive forecast are the fairer comparisons.

## Measured elasticity (fixed effects; standard errors clustered by product)

| | Olist | dunnhumby, month | dunnhumby, week |
|---|---:|---:|---:|
| Periods with a price move over 5% | 19% | 52% | 24% |
| Training months | -0.96 (se 0.19) | -2.62 (se 0.03) | -2.43 (se 0.03) |
| Test months | -1.40 (se 0.16) | -2.42 (se 0.04) | -2.36 (se 0.04) |
| Training months, promotions controlled | n/a | -2.02 (se 0.04) | -1.72 (se 0.03) |

Without promotion flags the estimate partly credits the promotion's effect to the price. Olist has no such flags, so its estimate may
carry the same bias, of unknown size. Two dunnhumby categories reach the -3.0 limit of `ELASTICITY_RANGE`, so their values are clipped.

## Back-test: when a price really moved, how well was the sales change predicted?

Test months, moves of at least 5%. Actual change in log units, net of the category's average change that period.
Calibration 1.0 means the predicted effect had the right size; above 1, the real effect was larger than predicted.

| | Olist (796 moves) | dunnhumby, month (24,038) | dunnhumby, week (37,069) |
|---|---:|---:|---:|
| No effect, MAE | 0.738 | 0.564 | 0.723 |
| Measured elasticity, MAE | 0.724 | 0.423 | 0.572 |
| Forest's price effect, MAE | 0.735 | 0.502 | 0.630 |
| Measured elasticity, calibration | 1.64 | 0.89 | 0.95 |
| Forest's price effect, calibration | 3.69 | 2.25 | 2.06 |
| Measured elasticity, correlation | 0.268 | 0.643 | 0.624 |
| Forest's price effect, correlation | 0.152 | 0.542 | 0.575 |

## Where recommendations land (+/-10% corridor, 15% margin floor, 5% volume limit)

Neither dataset has real costs. Costs here are synthetic, and they drive this result.

| | Olist | dunnhumby, month | dunnhumby, week |
|---|---:|---:|---:|
| Cost 50-75% of price: stopped by the volume limit | 100.0% | 60.7% | 63.4% |
| Cost 50-75%: at the profit peak | 0.0% | 18.3% | 15.4% |
| Cost 50-75%: at the corridor bottom (a cut) | 0.0% | 20.9% | 21.2% |
| Cost 75-85%: stopped by the volume limit | 100.0% | 100.0% | 100.0% |
