# Chapter 24 reference: vendor prices and prompt-caching rules (November 2026)

Companion to *Latency, Cost, Caching, and Backpressure* (Chapter 24 of the second
edition). The chapter's cost scenarios and its Layer 0 (provider prompt caching)
section rest on the vendor facts below. Each was read from the vendor's own page
on 2026-11-25. Prices and caching rules change; re-read the pages before you
reuse any figure, and record the date in your `SmartDocs:Pricing` entries.

## gpt-5.6-terra list prices (OpenAI)

Source: <https://developers.openai.com/api/docs/models/gpt-5.6-terra>, read 2026-11-25.

| Item | Price per 1M tokens |
|---|---|
| Input | $2.00 |
| Cached input | $0.20 |
| Cache write | 1.25 x the uncached input rate ($2.50) |
| Output | $12.00 |

Prompts over 272K input tokens are billed at 2x input and 1.5x output for the
whole request. These rates followed a price cut announced on 2026-08-22 (Terra
went from $2.50 / $15.00 to $2.00 / $12.00 per 1M input / output tokens).

The chapter's scenario table and Figure 2 price cached input at an assumed
$1.00 per 1M, deliberately above the listed $0.20, and carry no cache-write
term. At the listed $0.20, the lean scenario (1,800 input tokens, half cached,
200 output tokens) costs about $0.0044 per answer instead of $0.0051, before any
cache-write charge.

Azure OpenAI prices for the same model vary by deployment type (Global, Data
Zone) and context length. The Azure pricing page
(<https://azure.microsoft.com/pricing/details/azure-openai/>) lists GPT-5.6-terra
rows with input, cached input, cache write and output columns, but the figures
did not render as text when read on 2026-11-25; read them in the portal or the
pricing calculator for your region.

## Azure OpenAI prompt caching

Source: <https://learn.microsoft.com/en-us/azure/ai-foundry/openai/how-to/prompt-caching>
(page updated 2026-11-06), read 2026-11-25.

- A request is cacheable from 1,024 tokens, and the first 1,024 tokens must be
  identical to a recent request.
- **GPT-5.5 and earlier:** caching is automatic; hits after the first 1,024
  tokens grow in 128-token increments; there is no extra charge for cache writes.
  `prompt_cache_key` helps route requests that share a prefix.
- **GPT-5.6 and later:** explicit cache breakpoints (`prompt_cache_breakpoint`,
  with `prompt_cache_options.mode` `implicit` or `explicit` and a `ttl` of `30m`
  or, on supported APIs, `12h`) mark the reusable prefix. The 128-token rounding
  does not apply. Cache writes can be billed on top of discounted reads, reported
  as `cache_write_tokens`; charges for 12-hour cache writes apply to usage from
  2026-11-01.
- **Provisioned deployments:** cached input tokens do not consume PTU capacity
  for models before GPT-6. GPT-6 and newer account for cache reads and writes at
  normalized token weights.
- Prompt caches are not shared between Azure subscriptions.

SmartDocs reads the cached count as `UsageDetails.CachedInputTokenCount`.
`DeploymentPriceOptions` has no cache-write field, so on a model family that
bills writes the cost meter does not count that term.

## Anthropic prompt caching

Source: <https://platform.claude.com/docs/en/build-with-claude/prompt-caching>,
read 2026-11-25.

- Cache writes with a 5-minute TTL cost 1.25 x the base input price; with a
  1-hour TTL, 2 x.
- Cache reads cost 0.1 x the base input price, with per-model exceptions listed
  on the page.

## Provisioned throughput example

The chapter's PTU break-even uses hypothetical inputs (a 15-unit minimum at $260
per unit-month). They are not a quote; read the minimum deployment size and the
monthly or hourly reservation price for your model and region before you size a
reservation.
