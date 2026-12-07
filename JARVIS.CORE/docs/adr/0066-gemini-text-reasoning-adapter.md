# ADR 0066: a Gemini text reasoning adapter behind the existing provider seam

Status: **proposed, revision 2** (7 December 2026). R2 answers ADR66-M1, M2 and L1 by aligning outcomes with
`AnthropicMessagesAdapter` and `ProviderRetryAfter`. Owner request: "Since these are free api keys on Gemini we can add it" (the owner holds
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

1. **One new adapter, `GeminiGenerateContentAdapter`,** provider id `gemini` (`ProviderIds.Gemini`), registered beside the other two. Capabilities:
   `Conversation` and `JsonReasoning` only. No images (`AcceptsImages` false), no grounded search, no fallbacks, no prompt
   caching, no tools, until each is designed and reviewed.
2. **Request:** `POST https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent`, key in the
   `x-goog-api-key` header (never in the URL, so it can't reach logs), `systemInstruction` from the task instructions, `contents`
   mapped from messages (`assistant` → `model`), `generationConfig.maxOutputTokens` from the reviewed cap,
   `responseMimeType: application/json` for `JsonReasoning`. The model id is validated against `^[a-z0-9][a-z0-9.-]{0,63}$` and must
   not contain `..`. **Thinking:** `thinkingConfig.thinkingBudget` is sent only when the profile configures it (validated
   `> 0` and `< OutputLimit`, and part of the route revision); otherwise it is omitted and `maxOutputTokens` bounds thinking plus
   answer. **Response parsing:** text comes from `candidates[0].content.parts` **skipping every part with `thought: true`**;
   the raw response is bounded at 500,000 bytes and the text at 20,000 characters, as the other adapters.
3. **Cost and budget,** exactly as the other adapters:
   - the reservation is the worst case from the reviewed rate card (input estimate plus the full output cap) before sending;
   - actual cost from `usageMetadata`: all of `promptTokenCount` at the input rate (implicit cache hits inside it are billed
     at the full input rate, a conservative upper bound), and `candidatesTokenCount` **plus `thoughtsTokenCount`** at the output
     rate (thinking is billed as output). A non-zero `toolUsePromptTokenCount` is invalid usage, since tools are disabled;
   - **missing, unparseable or invalid usage, or a cost above the reservation,** marks the reservation
     `ReconciliationRequired = true` and fails closed with 502, exactly as `AnthropicMessagesAdapter` does. It never settles at
     the reservation and returns success.
4. **Outcomes, in this order:**
   1. **HTTP errors** go through `ProviderRetryAfter.RequireSuccess`: on 429 or 503 it records the cooldown (`RetryAfter`) and
      throws 429 or 502, keeping the reservation. **No paid request is ever retried automatically.** Other 4xx fail closed with a
      fixed message that never echoes the response body.
   2. **Valid usage is settled first,** whatever the finish reason, so a refused or truncated call is still charged correctly.
   3. Only `finishReason` `STOP` with non-empty answer text is a result and is written to `ProviderResults`.
   4. `MAX_TOKENS` fails closed with 502 ("the response is incomplete"), as `max_tokens` does for Anthropic; there is no
      truncated result. `SAFETY`, `RECITATION`, `BLOCKLIST`, `PROHIBITED_CONTENT`, any `promptFeedback.blockReason` and any
      unknown finish reason fail closed with 502. **None of these is written to `ProviderResults`**, so the service marks the
      attempt failed, and nothing is retried on another provider.
5. **Data:** Gemini is a new destination, so each profile routed to it names its `AllowedDataClasses` (the existing `RateCard`
   rule). Paid-tier Gemini API terms state prompts aren't used to improve Google's products; the unpaid tier's terms say they
   may be. **JARVIS must only be pointed at a key on the paid-tier billing account**, and the owner confirms that when
   configuring it. Private interview material and protected Forge data stay excluded by the existing data-class and privacy rules.
6. **Configuration the owner applies (not this ADR):** `Providers:gemini:ApiKey`; per profile, `Provider = gemini`, `Model`,
   `RateCardModel`, reviewed input and output USD per million, the review date and `AllowedDataClasses`. Defaults stay unchanged,
   so nothing routes to Gemini until the owner sets it.

## Checks the slices must carry

- Fixture HTTP only, no real calls: request shape (header key, no key in URL, role mapping, output cap, JSON mime type).
- Usage: thinking tokens charged at the output rate; missing or invalid usage, a non-zero tool-use count or a cost above the
  reservation sets `ReconciliationRequired` and returns 502; valid usage is settled before any refusal.
- Parsing: mixed thought and answer parts return only the answer (including `JsonReasoning`); oversized responses refuse.
- Thinking budget: omitted when unconfigured; refused when not `> 0` and `< OutputLimit`.
- Outcomes: `STOP` is the only result; `MAX_TOKENS`, each refusal and block reason, and an unknown reason return 502 with no
  `ProviderResults` write; 429/503 record the cooldown and are not retried; 4xx fails closed without echoing the body.
- Idempotency: a repeated operation returns the stored result without a second request.
- Routing: a profile without approved data classes refuses; an image or grounded-search task refuses on Gemini.

## Slices

1. The adapter, provider id and registration, with the fixture tests above. Not routed anywhere by default.
2. Documentation for the owner: the settings block to apply, the paid-tier check, the price review, and an explicit
   `MaxOutputTokens` for thinking models (the non-Anthropic default is 1,500 for Chat and 2,048 otherwise, too small for thinking
   plus answer).

## Owner questions

1. ~~Which feature first?~~ Answered below.
2. ~~Which model?~~ Answered below.

## Rejected

- **Treating credits as a separate, unlimited budget:** the budget policy counts spend at reviewed rates regardless of who pays.
- **The unpaid (free) tier key:** its terms allow use of prompts to improve products.
- **Silent cross-provider fallback:** the seam refuses rather than switching providers.

## Owner decisions (7 December 2026)

1. **Model: "Pro".** The first Gemini route uses a Gemini Pro model, chosen for depth. Pro models think by default, so the
   slice 2 guide sets an explicit `MaxOutputTokens` large enough for thinking plus answer, and its reviewed prices go into the rate
   card at setup. The global budget is unchanged; a Pro call reserves more, so fewer calls fit in the same monthly limit.
2. **First feature: "Private lesson".** The first route is the `LabDerivation` profile (AI-written private lessons from approved
   Lab sources, ADR 0049). Its existing gates are unchanged: `Lab:Derivation` stays off until the owner turns it on, the source
   must be approved, and the profile must name `AllowedDataClasses` before a new destination is used.
