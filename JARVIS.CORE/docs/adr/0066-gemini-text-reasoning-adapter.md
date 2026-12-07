# ADR 0066: a Gemini text reasoning adapter behind the existing provider seam

Status: **proposed** (7 December 2026). Owner request: "Since these are free api keys on Gemini we can add it" (the owner holds
Google Developer Program Cloud credits, £7.63 a month, and a £5 prepaid Gemini API credit on a paid-tier billing account).
Each implementation slice needs its own exact-source review. **Nothing here enables a paid call:** routing a feature to Gemini
stays an owner configuration step.

## Context

- Text reasoning is already provider-neutral: `TextReasoningService` selects an `ITextReasoningAdapter` by the profile's reviewed
  route (`RateCard.ReadText`), reserves the worst-case cost in the global `UsageBudget`, records `ProviderAttempts` and
  `ProviderResults` for idempotency, and refuses rather than falling back silently ("No fallback was attempted").
- Two adapters exist: OpenAI Responses and Anthropic Messages. `RateCard` already accepts any provider id on a profile
  (`Ai:Profiles:<profile>:Provider`), reads its key from `Providers:<provider>:ApiKey`, and **requires explicitly approved data
  classes** for any provider other than OpenAI.
- **The credits are not "free" in JARVIS's terms.** They pay Google for usage on a paid billing account; when they run out,
  usage bills the account. JARVIS's budget counts every call at its reviewed rate whether credit or card pays it, so the credits
  lower the owner's real bill but never raise JARVIS's limits (£10/month development, £100/month production target).

## Decision (proposed)

1. **One new adapter, `GeminiGenerateContentAdapter`,** provider id `gemini`, registered beside the other two. Capabilities:
   `Conversation` and `JsonReasoning` only. No images (`AcceptsImages` false), no grounded search, no fallbacks, no prompt
   caching, no tools, until each is designed and reviewed.
2. **Request:** `POST https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent`, key in the
   `x-goog-api-key` header (never in the URL, so it can't reach logs), `systemInstruction` from the task instructions, `contents`
   mapped from messages (`assistant` → `model`), `generationConfig.maxOutputTokens` from the reviewed cap,
   `responseMimeType: application/json` for `JsonReasoning`. The model id is validated against `^[a-z0-9.-]{1,64}$`.
3. **Cost and budget,** exactly as the other adapters:
   - the reservation is the worst case from the reviewed rate card (input estimate plus the full output cap) before sending;
   - actual cost from `usageMetadata`: `promptTokenCount` at the input rate, and `candidatesTokenCount` **plus
     `thoughtsTokenCount`** at the output rate (thinking is billed as output). Missing usage reconciles at the reservation;
   - a thinking budget is set so thinking plus answer stay within the reserved output cap.
4. **Outcomes:** `finishReason` `STOP` is a result; `MAX_TOKENS` is a truncated result, marked as such; `SAFETY`, `RECITATION`,
   `BLOCKLIST`, `PROHIBITED_CONTENT` or a `promptFeedback.blockReason` is a refusal, recorded and never retried on another
   provider; HTTP 429 and 5xx follow the existing retry-after and attempt rules; 400, 401 and 403 fail closed with a fixed message
   that never echoes the response body.
5. **Data:** Gemini is a new destination, so each profile routed to it names its `AllowedDataClasses` (the existing `RateCard`
   rule). Paid-tier Gemini API terms state prompts aren't used to improve Google's products; the unpaid tier's terms say they
   may be. **JARVIS must only be pointed at a key on the paid-tier billing account**, and the owner confirms that when
   configuring it. Private interview material and protected Forge data stay excluded by the existing data-class and privacy rules.
6. **Configuration the owner applies (not this ADR):** `Providers:gemini:ApiKey`; per profile, `Provider = gemini`, `Model`,
   `RateCardModel`, reviewed input and output USD per million, the review date and `AllowedDataClasses`. Defaults stay unchanged,
   so nothing routes to Gemini until the owner sets it.

## Checks the slices must carry

- Fixture HTTP only, no real calls: request shape (header key, no key in URL, role mapping, output cap, JSON mime type).
- Usage: thinking tokens charged at the output rate; missing usage reconciles at the reservation; cost never exceeds the reservation.
- Outcomes: each finish reason and block reason above; 429/5xx retry rules; 4xx fails closed without echoing the body.
- Idempotency: a repeated operation returns the stored result without a second request.
- Routing: a profile without approved data classes refuses; an image or grounded-search task refuses on Gemini.

## Slices

1. The adapter, provider id and registration, with the fixture tests above. Not routed anywhere by default.
2. Documentation for the owner: the settings block to apply, the paid-tier check, and the price review.

## Owner questions

1. Which features should use Gemini first? For example, AI feedback on practice answers (`Coach`) or AI-written private lessons.
2. Which model (for example a Flash model for cost, or a Pro model for depth)? Prices are reviewed into the rate card at setup.

## Rejected

- **Treating credits as a separate, unlimited budget:** the budget policy counts spend at reviewed rates regardless of who pays.
- **The unpaid (free) tier key:** its terms allow use of prompts to improve products.
- **Silent cross-provider fallback:** the seam refuses rather than switching providers.
