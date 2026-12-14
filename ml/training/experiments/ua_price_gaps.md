# Price gaps for identical products in two Ukrainian shops (pilot)

Source: `ua_price_gaps.py`, results in `ua_price_gaps_results.json`. Observed 4-5 November 2026. Nothing here feeds production.

**Question.** The synthetic layer assumes a competitor's price differs by ±5-15%. Is that what identical products show in Ukraine?

**Sample.** Citrus and Brain, five electronics categories. 241 pairs stored, 236 confirmed as the same new product, 93 in stock at both shops.

| In stock at both | Pairs | Identical price | Under 5% | 5-15% | Over 15% |
|---|---:|---:|---:|---:|---:|
| All | 93 | 81.7% | 93.5% | 5.4% | 1.1% |
| Smartphones | 8 | 100% | 100% | 0% | 0% |
| Laptops | 24 | 91.7% | 95.8% | 4.2% | 0% |
| TVs | 12 | 100% | 100% | 0% | 0% |
| Monitors | 18 | 55.6% | 94.4% | 0% | 5.6% |
| Headphones | 31 | 77.4% | 87.1% | 12.9% | 0% |

Gap = |a - b| / mean(a, b). Category rows have too few pairs to compare with each other.

**What this supports.** For these products at these two shops, the ±5-15% assumption is not what was observed: most prices were identical.

**What it does not support.**
- *That the Ukrainian market behaves this way.* Other shops were excluded because they refuse automated clients or their terms restrict this use, so this is two shops, chosen by access rather than at random.
- *That these are two independent competitors.* Identical non-round prices (6,709, 29,189, 100,455, 220,155 UAH) point to a shared source: manufacturer or distributor price lists, or some link between the shops. Two shops cannot separate these. No link between them was found, but it was not ruled out: Citrus's seller field names Citrus, while its legal entity was not established.
- *Anything about Olist.* Olist is a Brazilian marketplace with many sellers and other categories, and its model uses monthly average prices.
- *Price movement.* This is a snapshot over two days.

**Effect on recommendations: none.** Production prices now come from cost, measured elasticity and limits. The competitor price only feeds the forecast, where it is among the least important inputs (importance 0.012).
