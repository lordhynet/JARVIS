# ADR 0083: extracting CV text from Word and PDF files, without storing the file

Status: **proposed** (16 December 2026). This design needs review before any code, and the owner's answer on the new
dependencies (owner question 1). Each implementation slice needs its own exact-source review.

## Context

The Story Bank module lists "Binary document extraction" as remaining. The 7 December audit lists "Binary CV extraction
(PDF/Word)" as missing, with "design first: untrusted files". Today the browser import (`imports.js`) loads a plain-text or
Markdown file (400 KB at most) into the source text box. The owner reviews the text, confirms storage consent, and
`POST /api/imports` stores it with a provenance hash. A CV is usually a `.docx` or `.pdf`, so today the owner has to copy its text
by hand.

A CV file is untrusted input to a parser. The risks are parser bugs, decompression bombs (a `.docx` is a zip), very large or
deeply nested documents, slow parsing, and hidden content (macros, embedded objects, external links). It also holds personal data.

## Decision

1. **Extraction returns text only. It stores nothing and imports nothing.** A new owner-only route,
   `POST /api/imports/extract`, takes one file and returns `{ text, characters, truncated, format }`. The browser puts the text
   in the existing source box. The owner reads and edits it, and only then imports it through the **existing** `POST /api/imports`
   with its consent checkbox. The file is never written to disk, the database, logs or telemetry, and its name is not kept.
2. **The format is decided by content, not by the name or the declared type.** The route accepts a `.docx` only when the bytes
   start with the zip signature and the package has `word/document.xml`. It accepts a PDF only when the bytes start with `%PDF-`.
   Anything else, including `.doc`, `.rtf`, `.odt`, macro-enabled `.docm` and encrypted PDFs, gets 415 with a fixed message.
3. **Limits, all checked before or during parsing:**
   - upload: at most **2 MB**, enforced on this route (413 when over);
   - `.docx`: at most 200 zip entries, 20 MB total uncompressed, and a compression ratio of 100 or less per entry. Only the main
     document part is read. Headers, comments, embedded objects, external relationships and macros are never read or followed;
   - PDF: at most 30 pages. Only text is extracted, with no images, attachments, scripts, forms or OCR;
   - output: at most **100,000 characters** (the existing text box limit), with `truncated` set when cut;
   - time: a 10-second budget with cancellation checked between paragraphs and pages; when it runs out the route returns 422;
   - concurrency: **one extraction at a time** in the process (a semaphore), and a second request gets 429, so a large file
     can't starve the server.
4. **Text clean-up:** control characters are removed except newline and tab, runs of blank lines are collapsed, and leading and
   trailing space is trimmed. A file whose text is empty after clean-up (for example a scanned PDF) gets 422: "No text found.
   Scanned documents need OCR, which JARVIS does not do." The text is data only: it never goes to a model in this route. The
   existing import and CV-claim rules apply after the owner imports it.
5. **Errors never echo file content or parser messages.** Every failure maps to a fixed status and sentence (400, 413, 415, 422,
   429). Parser exceptions are caught and reported as 422 "The file could not be read", with no detail in the response or logs.
6. **Parsers (owner question 1):**
   - `.docx`: `DocumentFormat.OpenXml` (Microsoft, MIT);
   - PDF: `UglyToad.PdfPig` (Apache-2.0).

   Both are managed .NET libraries, with no native code and no external process. They are pinned to exact versions, added to
   `Jarvis.Orchestrator` only, and wrapped behind an `IDocumentTextExtractor` port so either can be replaced.
7. **Browser:** the existing file picker also accepts `.docx` and `.pdf`. A text file is read locally as today. A binary file is
   sent to the extract route, and the box is filled with "Check the extracted text before importing. Formatting is not kept."
   Nothing is imported automatically, and the consent checkbox stays required.
8. **No paid AI, state, migration or cost.**

## Checks the slices must carry

- **Format detection:** a `.pdf` name on a zip, a `.docx` name on PDF bytes, `.docm`, `.doc`, random bytes and an encrypted PDF
  are each refused with the right status.
- **Limits:** 2 MB + 1 byte gives 413. A zip with too many entries, with a too-high ratio, or that inflates past 20 MB gives 422,
  and this is detected before full inflation. 31 pages gives 422. Output over 100,000 characters is cut and marked
  `truncated`. A slow-parse fixture gives 422 from the time budget. A concurrent second request gets 429.
- **Content:** headers, comments, hidden text in other parts and external links are absent from the output. Control characters
  are stripped. An empty-text PDF gives the "No text found" 422.
- **Privacy:** nothing is written. A test store sees no new records, and a log capture contains neither the fixture text nor the
  file name. Error bodies contain no fixture text.
- **Route:** owner only (401/403 before any parsing), and the response shape is as above.
- **Browser:** a `.txt` file stays local. A `.docx` fills the box through the route and does not import. An error shows the fixed
  message.

## Slices

1. The port, `.docx` extraction, the route with every limit and check above, and the tests.
2. PDF extraction behind the same port, with its tests.
3. The browser file picker and messages, with browser tests.

## Owner questions

1. **New dependencies:** may JARVIS add `DocumentFormat.OpenXml` (MIT) for Word and `UglyToad.PdfPig` (Apache-2.0) for PDF?
   They would be the first document parsers in Core. Without them, this ADR stays unbuilt.
2. **Limits:** are 2 MB and 30 pages enough for your CV files?

## Rejected

- **Storing the uploaded file:** the owner imports the reviewed text, which already has provenance. Keeping the original adds a
  personal-data object with retention and erasure duties for no benefit.
- **Extracting in the browser (pdf.js and a zip library):** this needs a larger client dependency and moves parsing and its
  limits out of Core, where business logic belongs.
- **Sending the file to a model for extraction:** paid, sends personal data to a provider, and isn't needed for text.
- **OCR for scanned files:** a heavier dependency and less reliable. Scanned CVs can still be pasted as text.
- **`.doc`, `.rtf` and `.odt`:** older or rarer formats with more parser risk; a CV can be saved as `.docx` or PDF.
