# ADR 0051: Image input on the shared reasoning path

Status: **proposed** (revision 2). Date: 4 December 2026. **Needs design review before any code.** Nothing in this record is built.

## Context
- **The owner chose this.** For ADR 0050 (AI notes on a notebook, select-and-ask), the owner chose on 3 December 2026 that **the model sees an image of the selection**. ADR 0050 says a separate, reviewed change must first add image input to the shared reasoning path, covering the rate card, the data class, the allowed providers, the size and type limits, and the image never being stored or cached. This is that change.
- **What the shared path does today:**
  - **It takes text only:** `TextReasoningTask.Messages` is a list of `(Role, Text)`.
  - **It caps a request at 180,000 bytes,** in two places: `TextReasoningService.PrepareAsync` on the serialised task, and `ManagedAi.TextAsync` on the serialised OpenAI payload.
  - **It reserves the worst case before calling** (ADR 0044), at two levels:
    - `PrepareAsync` reserves `MaximumCost(taskBytes + 32,768)`;
    - each adapter then requires that reservation to cover `MaximumCost(payloadBytes + 8,192)` on its own HTTP payload (`ManagedAi` for OpenAI, `AnthropicMessagesAdapter` for Anthropic), so the first always covers the second.

    `MaximumCost(input)` prices `input` tokens at the highest input price, plus the full output limit, on the route and every fallback.
  - **Replay:** the task is fingerprinted from `{ task, route }`. A retry replays only from a raw reply kept in `ProviderResults`. A task with `DoNotCacheResult` keeps no reply, so a retry of the same operation is refused, not repeated (ADR 0048).
- **Applying today's rules to an image fails both limits.** A 1 MB image is 1.4 MB as base64, far over 180,000 bytes, and counting its bytes as tokens would reserve about a thousand times the real bill. Providers bill an image by its pixel size: a 1024 × 1024 image is about 1,000–1,600 input tokens.

## Decision (proposed)

### 1. One image, attached beside the task, never serialised with it
- **`TextReasoningTask` gains `Images`,** a list of `ReasoningImage(string MediaType, byte[] Data)`, **excluded from JSON** (`[JsonIgnore]`). It never enters the serialised task, provider attempt records, logs, exceptions or replay records. **A text-only task is byte-identical,** so its fingerprint, and any cached replay it has, is unchanged.
- **At most one image per task** in this step.
- **The fingerprint:** a task with an image is fingerprinted from `{ task, route, imageSha256 }`, with the image's SHA-256 as lower-case hex, never its bytes. Reusing an operation id with a different image fails that check: 409 "Reasoning request ID was reused for another task or route."
- **No replay of an image task:** since §3 requires `DoNotCacheResult`, no raw reply is kept. Retrying the same operation id with the same image is refused like any uncached task (409 "automatic replay is blocked"), never sent twice. Replay for the caller belongs to its own record (ADR 0050 §4, `LabAskRequests`).

### 2. What an image may be
These are checked in `PrepareAsync` before any reservation. A failure is 400 and nothing is recorded.
- **Type:** `MediaType` must be exactly `"image/png"`; no other declared type is forwarded. The bytes must also start with the 8-byte PNG signature.
- **Size:** `Data` is non-null, at least 33 bytes (the signature plus a complete `IHDR` chunk) and at most **1,048,576 bytes** (ADR 0050 §2).
- **Header:**
  - bytes 8–11 are the big-endian chunk length **13**, and bytes 12–15 are ASCII `"IHDR"`;
  - width (bytes 16–19) and height (bytes 20–23) are big-endian unsigned integers, each from 1 to **1,024**.

  Nothing beyond that header is decoded.
- **The message:** the task's last message must be from the user (400 otherwise). Adapters attach the image to that message only.
- **The two 180,000-byte caps apply to text only:**
  - `PrepareAsync` measures the serialised task, which never contains the image (§1);
  - `ManagedAi.TextAsync` and `AnthropicMessagesAdapter` measure their payload **before the image content is inserted**, or equivalently exclude the base64 string.

  The image's own cap is the 1 MB above.

### 3. Which routes and tasks may take an image
- **The rate card field.** A route accepts images only when its rate card has a reviewed **`ImageInputTokensMax`**: the most input tokens that provider and model bill for one image of up to 1,024 × 1,024 at the pinned detail level below, recorded with its source and review date.
  - **Absent:** images are disabled on that route, and a task with an image is refused with 403 before any reservation.
  - **Zero, negative or above 100,000:** the configuration is invalid, and `RateCard` refuses to read it (503), as for other bad rate-card values.
  - **The route's revision** (`ModelRoute.Revision`) includes the value, so changing a reviewed maximum changes the route's fingerprint.
  - **Fallbacks:** every fallback route must carry its own value too, or the task is refused (403).
- **Data class:** a task with an image must itself be `ReasoningDataClass.Personal` (403 otherwise, even on a route allowed for both classes), on a route with the cloud-processing consent it already requires.
- **No caching:** a task with an image must set `DoNotCacheResult` (400 otherwise). The raw reply is then never kept in `ProviderResults`, on success, failure or discard.
- **Adapters** declare image input. An adapter that doesn't refuses an image task (403).
  - **OpenAI Responses:** the input is the structured message array, and the last user message's content is `[{ type: "input_text", text }, { type: "input_image", image_url: "data:image/png;base64,…", detail: "high" }]`. `detail` is pinned to `"high"`, and the rate card's `ImageInputTokensMax` for an OpenAI route is reviewed for `"high"`.
  - **Anthropic Messages:** the last user message's content is `[{ type: "image", source: { type: "base64", media_type: "image/png", data: "…" } }, { type: "text", text }]`.

### 4. Reserving the worst case
- **`ReviewedTextRates.MaximumCost(int textInput, int images = 0)`** prices each hop (the route and every fallback) as `(textInput + images × thatHop.ImageInputTokensMax)` input tokens at that hop's highest input price, plus its full output limit. The sum is computed in `long` with overflow checks. Each hop is priced with its own maximum, so a fallback with a larger image allowance is covered.
- **The two levels keep their headroom:**
  - `PrepareAsync` reserves `MaximumCost(taskBytes + 32,768, images)`;
  - each adapter requires the reservation to cover `MaximumCost(textPayloadBytes + 8,192, images)`.

  The first still always covers the second, because the text measured is the same text plus envelope fields, and the image term is identical.
- **If reported usage exceeds the reservation,** the existing reconciliation path applies (`ReconciliationRequired`). No new spend path; the global budget, pause and lanes apply as now (ADR 0044).

### 5. Never kept
- **The image bytes live only in memory for the call.** They are never written to:
  - runtime state;
  - `ProviderAttempts` or `ProviderResults`;
  - logs or observability spans (only "1 image, N bytes, W×H" may be logged);
  - exception text;
  - disk.
- **Failure messages never include image data.**

## Required tests (all with fixture providers; no paid call)
- **Validation:** each case is 400 with nothing recorded and no reservation:
  - a media type other than `image/png`;
  - a wrong signature;
  - null, 32 bytes, or 1,048,577 bytes;
  - an `IHDR` length that isn't 13, a first chunk that isn't `IHDR`, or a truncated header;
  - width or height of 0 or 1,025;
  - two images;
  - a last message from the assistant.
- **Route and task gating:**
  - no `ImageInputTokensMax` gives 403;
  - a fallback without it gives 403;
  - a configured value of 0, −1 or 100,001 gives 503 from `RateCard`;
  - changing the value changes the route revision;
  - a `Public` task on a route allowed for both classes gives 403;
  - `DoNotCacheResult` false gives 400;
  - an adapter without image input gives 403.
- **Reservation and caps:**
  - a 900 KB PNG, whose base64 exceeds 180,000 bytes, passes through `TextReasoningService.ReasonAsync` on both the OpenAI and the Anthropic adapter, including each adapter's reservation check;
  - the reservation equals `MaximumCost(taskBytes + 32,768, 1)`;
  - a fallback with a larger `ImageInputTokensMax` than its primary is priced at its own value;
  - the 180,000-byte caps still refuse oversized text.
- **Fingerprint and replay:**
  - a text-only task's fingerprint is unchanged;
  - the same operation id with a different image is 409 (reused);
  - the same operation id with the same image is 409 (automatic replay blocked), and the provider is called once.
- **Payload shape,** exactly as each adapter sends it: OpenAI `input_text` and `input_image` with `detail: "high"` and a `data:image/png;base64,` URL; Anthropic `image` with a `base64` source, then `text`.
- **Never kept:** after a successful call, a provider failure, and an uncertain outcome, none of the following contains the base64 text:
  - runtime state;
  - `ProviderAttempts`;
  - `ProviderResults`;
  - the export;
  - the captured log.

## Not in this step
- More than one image, other formats, or larger images.
- Images in voice, drills, or any route other than one configured for the Lab ask profile.
- Any rate-card values. Setting `ImageInputTokensMax` for a real route is a live configuration change for the owner, like the other `AI:*` settings.

## Consequences
- ADR 0050's ask can send the selection as an image with an honest worst-case reservation, not a thousandfold one.
- One optional task field and one optional rate-card field, both additive. Text-only tasks, their fingerprints and their replays are unchanged.
- Each image-capable route needs a reviewed per-image token maximum, for the pinned detail level, before it can be used.
