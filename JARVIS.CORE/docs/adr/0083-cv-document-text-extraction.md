# ADR 0083: extracting CV text from Word files (and later PDF), without storing the file

Status: **accepted; Word slices built** (16 December 2026; revised after review findings E366-1 and E366-2, and again for E366-1 in R3). Slice 1 (the Word reader and route) and slice 2 (the browser picker) are built. PDF (slice 4) is not built,
and needs its own revision of this ADR. Each implementation slice needs its own exact-source review.

## Context

The Story Bank module lists "Binary document extraction" as remaining. The 7 December audit lists "Binary CV extraction
(PDF/Word)" as missing, with "design first: untrusted files". Today the browser import (`imports.js`) loads a plain-text or
Markdown file (400 KB at most) into the source text box. The owner reviews the text, confirms storage consent, and
`POST /api/imports` stores it with a provenance hash. A CV is usually a `.docx` or `.pdf`, so today the owner has to copy its text
by hand.

A CV file is untrusted input to a parser. The risks are parser bugs, decompression bombs (a `.docx` is a zip), very large or
deeply nested documents, slow parsing, and hidden content (macros, embedded objects, external links). It also holds personal data.

A time limit is only real if the code doing the work checks it. .NET cancellation is cooperative: a call into a library that
does not check the token keeps running, and a wrapper that stops waiting for it (`Task.Run` with `WaitAsync`) only abandons the
work, it does not stop it. So this design only accepts a format when every long-running step is either JARVIS's own loop, which
checks the limits on every read, or runs behind a boundary that can be killed.

## Decision

1. **Extraction returns text only. It stores nothing and imports nothing.** A new owner-only route,
   `POST /api/imports/extract`, takes one file and returns `{ text, characters, truncated, format }`. The browser puts the text
   in the existing source box. The owner reads and edits it, and only then imports it through the **existing** `POST /api/imports`
   with its consent checkbox. The file is never written to disk, the database, logs or telemetry, and its name is not kept. The
   route reads the request body into memory itself (at most 2 MB); it does not use form-file buffering, which can spill to a
   temporary file.
2. **Word (`.docx`) is read by JARVIS's own bounded reader, from memory only, with a cooperative processing budget.** It uses
   only the .NET libraries already in Core: `System.IO.Compression.ZipArchive` and `System.Xml.XmlReader`. The contract is:
   - **Input is owned memory, never a stream.** The port is `Extract(ReadOnlyMemory<byte> file, ExtractionBudget budget)`. The
     route has already read the whole body (at most 2 MB) into a buffer it owns. No call in the reader waits on I/O, a network
     or another process, so no call can block. The port takes no `Stream`, so callers cannot pass one in.
   - **Every byte the reader consumes passes a check.** The archive and each part are read through a JARVIS `BudgetStream` over
     that memory. Each `Read` returns at most **16 KB**, whatever the caller asks for, and before returning it checks the
     deadline, the request token, the inflated-byte total (20 MB) and the entry's ratio (100). `XmlReader` gets its input only
     through this stream. So even one very large XML node is consumed 16 KB at a time, with a check each time. The extraction
     loop also checks on every node, along with the output length (100,000 characters) and the element depth (at most 256).
   - **The work between two checks is bounded by bytes, not by the document.** It is at most the CPU work of inflating and
     scanning one 16 KB chunk, plus the zip central directory read when the archive opens. The central directory is at most
     2 MB, and its entry count is read from the end-of-central-directory record and limited to 200 before `ZipArchive` parses
     it. This is a **cooperative budget with a small bounded overshoot**, not an interruption of an arbitrary blocking call.
     That is enough here because nothing in the path can block.
   - When a check fails the reader throws. The streams and the archive are disposed in `finally`, and the call returns before
     the response is written, so no work continues after it.
3. **The Word package is classified from its declared types, not its name or zip signature (E366-2).** In order, before any
   text is read:
   - the bytes start with the zip signature, and the end-of-central-directory record declares at most **200 entries** (checked
     before the archive is opened);
   - `_rels/.rels` has exactly one `officeDocument` relationship. It is internal (no `TargetMode="External"`) and names one part;
   - `[Content_Types].xml` gives that part exactly the content type
     `application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml` (an ordinary document);
   - the package has no `vbaProject.bin`, `vbaData.xml` or other `vba` part, whatever the declared types say.

   Anything else gets 415 with a fixed message:
   - the macro-enabled main types (`application/vnd.ms-word.document.macroEnabled.main+xml`, and the macro-enabled template);
   - the template types;
   - a missing, duplicated or conflicting declaration, or an external main target;
   - `.doc`, `.rtf`, `.odt`, random bytes and PDF (until slice 4).

   The **file name and declared upload type are ignored** for classification. A macro-enabled package renamed `.docx` is refused
   by its content type. An ordinary document is accepted whatever its name. Both XML reads use the same bounded reader, with
   `DtdProcessing.Prohibit`, no resolver, and `MaxCharactersInDocument` set. Reading these two metadata parts is classification
   only. Text comes only from the main document part. Headers, footers, comments, footnotes, embedded objects, other parts and
   every relationship target are never read or followed.
4. **Limits (Word):**
   - upload: at most **2 MB**, enforced while reading the body (413 when over);
   - zip: at most 200 entries; ratio at most 100 per entry read (from the entry's declared sizes before inflating, and again
     from the counted bytes while inflating); at most 20 MB inflated in total;
   - output: at most **100,000 characters** (the existing text box limit), with `truncated` set when cut. Reading stops there;
   - one reader step: at most **64 KB** of inflated input. Ordinary text streams in small pieces, so it stops near the output limit
     however long one text node is. `XmlReader` loads some other nodes whole before the code can see them (a CDATA section, an
     attribute value). A step that needs more than 64 KB is therefore refused while it is being read, with 422 "The file could
     not be read". Smaller CDATA inside a Word text element is kept as text, in order;
   - time: the 10-second processing budget above, checked at every 16 KB read and every node. When it is exceeded, the route
     returns 422 "The file took too long to read". The overshoot past the deadline is the work of one 16 KB chunk;
   - concurrency: **one extraction at a time** in the process. A second request gets 429 straight away. The slot is released in
     `finally` only after the reader has returned or thrown, so it always matches work that is actually running. Because every
     read checks the budget, the slot is held for at most about the deadline plus one chunk's work.
5. **Text clean-up:** paragraphs become lines, tabs and breaks become tab and newline, control characters are removed except
   newline and tab, runs of blank lines are collapsed, and leading and trailing space is trimmed. A file whose text is empty
   after clean-up gets 422: "No text found." The text is data only: it never goes to a model in this route. The existing import
   and CV-claim rules apply after the owner imports it.
6. **Errors never echo file content or parser messages.** Every failure maps to a fixed status and sentence (400, 413, 415, 422,
   429). Exceptions from the zip or XML readers are caught and reported as 422 "The file could not be read", with no detail in
   the response or logs.
7. **PDF is deferred to slice 4, behind a boundary that can be killed (E366-1).** A PDF parser such as `UglyToad.PdfPig`
   (Apache-2.0) parses a page in one library call that does not check a cancellation token, so an in-process deadline cannot
   stop it. PDF support therefore waits for a revision of this ADR that runs the parser in a short-lived child process. That
   process would be the same Core executable in an extract-only mode, with no network, database or settings. It would get the
   bytes on standard input and return text on standard output, and Core would kill it (`Kill(entireProcessTree: true)`) at the
   deadline and cap its memory. That revision needs its own review and the owner's answer on the dependency. It is not
   approved by this ADR. Until then a PDF gets 415: "PDF is not supported yet. Paste the text instead."
8. **Browser:** the existing file picker also accepts `.docx`. A text file is read locally as today. A `.docx` file is sent to the
   extract route, and the box is filled with "Check the extracted text before importing. Formatting is not kept." Nothing is
   imported automatically, and the consent checkbox stays required. The existing disconnect and erase fences, and the
   latest-selection rule, apply to the extract reply as they do to other owner reads.
9. **No paid AI, state, migration, dependency or cost** for the Word slices.

## Checks the slices must carry

- **Classification (E366-2):**
  - a normal `.docx` succeeds;
  - a macro-enabled package is 415, with and without a VBA part, and also when named `.docx`;
  - a template, a macro-enabled template, a package with two `officeDocument` relationships, an external main target, a
    missing or conflicting content-type declaration, and an ordinary content type with a `vbaProject.bin` part are each 415;
  - random bytes, a `.doc`, an `.odt` and a PDF are 415;
  - an ordinary document named `.pdf` succeeds, because the name is ignored.
- **Limits and the time bound (E366-1):**
  - 2 MB + 1 byte gives 413, without reading past the limit;
  - 201 entries gives 422 before the archive is opened;
  - a part whose declared ratio is over 100 gives 422 before inflating;
  - a part that inflates past 20 MB, or past its declared size, gives 422, and the counted inflated bytes stop near the limit;
  - output over 100,000 characters is cut and marked `truncated`, and reading stops there;
  - **the budget is checked inside one large node:** the main part holds a single text node of several megabytes, and a
    test clock makes the deadline pass partway through it. Extraction gives 422, and the bytes `BudgetStream` delivered after
    the expiry are at most one 16 KB chunk. The test then checks that the archive and streams are disposed and that the reader
    has returned before the response;
  - **overshoot is measured:** with a deadline that has already passed when extraction starts, the reader throws at the first
    check, having consumed no more than one chunk;
  - long text, very deep nesting (over 256 gives 422), and a very large number of small nodes each end within the budget;
  - the end-of-central-directory entry count over 200 gives 422 before `ZipArchive` is created;
  - the port accepts only `ReadOnlyMemory<byte>`, and the route never hands the reader a request stream (checked in the
    route test);
  - two concurrent requests give one result and one 429. A third request after the first finishes is admitted, which shows the
    slot is released only after the work ends;
  - request cancellation stops the reader and releases the slot.
- **Content:** headers, footers, comments, footnotes, hidden parts and external links are absent from the output. Control
  characters are stripped. A document with no text gives the "No text found" 422.
- **Privacy:**
  - nothing is written: a test store sees no new records, and no file appears in the temporary folder;
  - a log capture contains neither the fixture text nor any name;
  - error bodies contain no fixture text.
- **Route:** owner only (401/403 before reading the body), and the response shape is as above.
- **Browser:** a `.txt` file stays local. A `.docx` fills the box through the route and does not import. An error shows the fixed
  message. Disconnect and erase discard a pending reply.

## Slices

1. The bounded Word reader, the classification, the route with every limit and check above, and the tests.
2. The browser file picker and messages, with browser tests.
3. (Reserved.)
4. PDF in a killable child process: a separate revision of this ADR, reviewed first, and only with the owner's answer on the PDF
   library.

## Owner questions

1. **PDF later:** may a later revision add `UglyToad.PdfPig` (Apache-2.0) for PDF, run in a separate process that JARVIS kills at
   the time limit? The Word slices need no new dependency.
2. **Limits:** is 2 MB enough for your CV files?

## Rejected

- **`DocumentFormat.OpenXml` for Word:** it would be a new dependency, and its document loading runs in calls that JARVIS does not
  control, so the deadline could not be checked inside them. The bounded reader needs only the zip and XML readers Core already
  has, and every step checks the limits.
- **A `Task.Run` timeout around an in-process parser:** it stops waiting, not working. The abandoned parse would keep running
  and could overlap the next one.
- **Promising to interrupt a blocking read:** checking a clock before or after a call cannot stop a call that blocks. This design
  avoids blocking calls instead: the reader only ever reads owned memory.
- **Storing the uploaded file:** the owner imports the reviewed text, which already has provenance. Keeping the original adds a
  personal-data object with retention and erasure duties for no benefit.
- **Extracting in the browser (pdf.js and a zip library):** this needs a larger client dependency and moves parsing and its
  limits out of Core, where business logic belongs.
- **Sending the file to a model for extraction:** paid, sends personal data to a provider, and isn't needed for text.
- **OCR for scanned files:** a heavier dependency and less reliable. Scanned CVs can still be pasted as text.
- **`.doc`, `.rtf` and `.odt`:** older or rarer formats with more parser risk; a CV can be saved as `.docx`.
