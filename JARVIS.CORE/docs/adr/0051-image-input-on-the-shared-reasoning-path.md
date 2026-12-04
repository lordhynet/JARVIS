# ADR 0051: Image input on the shared reasoning path

Status: **proposed**. Date: 4 December 2026. **Needs design review before any code.** Nothing in this record is built.

## Context
- **The owner chose this.** For ADR 0050 (AI notes on a notebook, select-and-ask), the owner chose on 3 December 2026 that **the model sees an image of the selection**. ADR 0050 says a separate, reviewed change must first add image input to the shared reasoning path, covering the rate card, the data class, the allowed providers, the size and type limits, and the image never being stored or cached. This is that change.
- **What the shared path does today** (`TextReasoningService`, `ManagedAi`, `TextReasoningAdapters`):
  - **It takes text only:** `TextReasoningTask.Messages` is a list of `(Role, Text)`.
  - **It caps a request at 180,000 bytes** of serialised payload (`ManagedAi.TextAsync`).
  - **It reserves the worst case before calling,** with `ReviewedTextRates.MaximumCost(inputBytes)`. That treats every input byte as a token at the highest input price, plus the full output limit, across the route and its fallbacks.
  - **It fingerprints the serialised payload** for replay, and keeps the raw reply in `ProviderResults` unless `DoNotCacheResult` (ADR 0048).
- **Applying today's rules to an image fails both limits.** A 1 MB image is 1.4 MB as base64, far over the 180,000-byte cap. Counting its bytes as tokens would reserve roughly a thousand times what the provider actually bills: providers bill an image by its pixel size, so a 1024 × 1024 image is about 1,000–1,600 input tokens, not 1.4 million.

## Decision (proposed)

### 1. One image, attached beside the task, never serialised with it
- **`TextReasoningTask` gains `Images`,** a list of `ReasoningImage(string MediaType, byte[] Data)`. It is **excluded from JSON** (`[JsonIgnore]`), so it never enters:
  - the serialised task;
  - provider attempt records, logs, exceptions or replay records.

  An existing task without images is unchanged byte for byte.
- **The replay fingerprint covers the image** through its SHA-256 (lower-case hex), never through its bytes. The same operation id with a different image is a conflict, as with different text.
- **At most one image per task** in this step.

### 2. What an image may be
These are checked before any reservation, and a failure is 400 with nothing recorded.
- **Type:** PNG only (`image/png`), confirmed by the 8-byte PNG signature, not by the declared type.
- **Size:** at most **1,048,576 bytes** (ADR 0050 §2).
- **Dimensions:** read from the `IHDR` chunk, which must come first. Width and height are each 1 to **1,024 pixels**. The image is not decoded beyond that header.
- **Exempt from the text cap:** an image doesn't count towards the 180,000-byte text payload cap. Its own cap is the one above.

### 3. Which routes may take an image
- **A route accepts images only when its rate card says so,** with a new reviewed field `ImageInputTokensMax`: the most input tokens that provider and model bill for one image of up to 1,024 × 1,024 pixels, recorded with its source and review date, like the other rate-card fields.
  - When it is absent or zero, a task with an image is refused (403, "this route doesn't take images") before any reservation.
  - Fallback routes must each carry it too, or the task is refused.
- **Data class:** a task with an image must be `ReasoningDataClass.Personal`, on a route allowed for personal data with the cloud-processing consent the route already requires. A public-data route never receives an image.
- **No caching:** a task with an image must set `DoNotCacheResult`, or it is refused (400). The raw reply is then never kept in `ProviderResults` (ADR 0048), on success, failure or discard.
- **Adapters:** an adapter that doesn't declare image input refuses the task (403). This step adds it to the OpenAI Responses adapter (an `input_image` part as a base64 `data:` URL) and the Anthropic Messages adapter (an `image` content block with a base64 source), on the final user message only.

### 4. Reserving the worst case
- **The reservation becomes** `MaximumCost(textBytes + 8,192 + images × ImageInputTokensMax)`. The text part is unchanged. Each image is priced at its route's reviewed maximum, at the route's highest input price, for the route and every fallback. That is always at least what the provider can bill, so the existing settle-and-reconcile rules are unchanged.
- **If the provider's reported usage exceeds the reservation,** the existing reconciliation path applies (`ReconciliationRequired`). No new spend path is added, and the global budget, pause and lanes apply as now (ADR 0044).

### 5. Never kept
- **The image bytes live only in memory for the call.** They are never written to:
  - runtime state;
  - `ProviderAttempts` or `ProviderResults`;
  - logs or observability spans (only "1 image, N bytes, W×H" may be logged);
  - exception text;
  - disk.
- **Failure messages never include image data.**

## Required tests (all with fixture providers; no paid call)
- **Validation:** PNG signature, size limit, `IHDR` first, dimensions 1–1,024, one image; each refused with nothing recorded.
- **Route gating:**
  - no `ImageInputTokensMax` gives 403;
  - a fallback without it gives 403;
  - a public-data route gives 403;
  - `DoNotCacheResult` false gives 400;
  - an adapter without image input gives 403.
- **Reservation:** equals the formula for the route and its fallbacks; the image bytes don't count as text; the 180,000-byte text cap still applies to the text.
- **Fingerprint:** the same image replays; a different image with the same operation id is 409; a task without images keeps its old fingerprint.
- **Payload shape,** exactly as each adapter sends it: OpenAI `input_image` with a `data:image/png;base64,` URL; Anthropic `image` with a `base64` source.
- **Never kept:** after a successful call, a provider failure, and an uncertain outcome, none of runtime state, `ProviderAttempts`, `ProviderResults`, the export or the captured log contains the base64 text or the image's hash prefix (beyond the replay fingerprint).

## Not in this step
- More than one image, other formats, or larger images.
- Images in voice, drills or any route other than one configured for the Lab ask profile.
- Any rate card values. Setting `ImageInputTokensMax` for a real route is a live configuration change for the owner, like the other `AI:*` settings.

## Consequences
- ADR 0050's ask can send the selection as an image with an honest worst-case reservation, not a thousandfold one.
- One optional task field and one optional rate-card field, both additive; text-only tasks are unchanged.
- Each image-capable route needs a reviewed per-image token maximum before it can be used.
