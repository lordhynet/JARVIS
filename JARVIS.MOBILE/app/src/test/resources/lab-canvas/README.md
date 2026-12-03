# Lab canvas fixtures (ADR 0050 §1a)

Shared by the phone and Core. `InkSyncTest` checks that the phone's own writer produces `v1-owner-strokes.json` and that its reader
refuses `future-version.json`; Core's `LabCanvasInspectorTests` reads the same files. Visible owner strokes in
`v1-owner-strokes.json`: `a` and `c` (`b` and `x` are removed). `empty.json` is an empty notebook.
